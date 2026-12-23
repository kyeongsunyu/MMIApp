using System;
using System.Threading;
using Euresys.EGrabber;
using Action = System.Action;
using Buffer = System.Buffer;

namespace MMI
{
    // The eGrabber (Coaxlink, CoaXPress) acquisition behind Auto > VISION,
    // ported from GrabDemo's CEGrabberController.
    //
    // The camera is used as it is configured: nothing here writes a feature of
    // the camera (the remote device). GrabDemo forced OperationMode = Area and
    // ExposureTime = 5000 on open, wrote Width / Height / OffsetX / OffsetY from
    // its buffer dialog and set the stream's BufferHeight to the camera height;
    // none of that is ported. What remains is grabber side only: the buffer
    // ring (ReallocBuffers), the scan length, and starting and stopping the
    // acquisition.
    //
    // That rule was briefly broken to chase a scan that kept ending at 512
    // lines, by writing the camera's Height. It was the wrong culprit twice
    // over: the limit was the grabber's ScanLength, and a line scan camera's
    // Height is 1 and read only - it sends one line per trigger and the
    // grabber decides where a frame ends. Hence NoteCameraHeight, which reads
    // and reports and writes nothing.
    //
    // The one deliberate exception is live mode (SetLiveFeatures): for the
    // length of a GRAB or SNAP the camera is put in free run, and put back.
    //
    // This is the only class that names the Euresys types, so a PC without the
    // eGrabber runtime fails in Open (FileNotFoundException), which FormVision
    // turns into the offline screen.
    //
    // A worker thread pops the buffers. Each frame shown is normalised to 8 bit
    // packed grey (pitch == width) and kept as the latest frame; FrameReady is
    // raised once until the UI takes it, so a slow UI always sees the newest
    // frame instead of a backlog.
    sealed class VisionGrabber : IDisposable
    {
        public const int DefaultBufferCount = 8;
        private const ulong PopTimeoutMs = 200;

        private EGenTL gentl;
        private EGrabber grabber;

        private Thread worker;
        private volatile bool bStopRequest;
        private volatile bool bGrabbing;

        private readonly object frameLock = new object();
        private byte[] latestFrame = new byte[0];
        private int nLatestWidth, nLatestHeight;
        private bool bFrameReady;
        // The latest frame as the camera sent it, kept only for a scan or a
        // SNAP of more than 8 bit; null otherwise. spareRaw is the one the
        // screen is done with: a scan's is 600 MB, so it is used again.
        private VisionRaw latestRaw, spareRaw;
        private int nFramePending;
        private int nFirstFrame;
        private int nTickLastShown;

        private long nReceived, nDisplayed, nRejected;
        private string strLastFormat = "", strLastError = "";

        public int BufferCount { get; private set; } = DefaultBufferCount;
        public int CameraWidth { get; private set; }
        public int CameraHeight { get; private set; }
        public string PixelFormat { get; private set; } = "";
        public string DeviceName { get; private set; } = "";

        // Minimum spacing of the frames handed to the screen; 0 shows every
        // frame the screen can keep up with.
        public int DisplayIntervalMs { get; set; } = 33;

        public bool IsGrabbing { get { return bGrabbing; } }
        public long FramesReceived { get { return Interlocked.Read(ref nReceived); } }
        public long FramesDisplayed { get { return Interlocked.Read(ref nDisplayed); } }
        public long FramesRejected { get { return Interlocked.Read(ref nRejected); } }
        public string LastFormat { get { lock (frameLock) return strLastFormat; } }
        public string LastError { get { lock (frameLock) return strLastError; } }

        // Raised on the worker thread. FrameReady once per frame the screen has
        // to take with TakeFrame; Stopped when an acquisition ends, by FREEZE,
        // after the frame of a SNAP or on an error.
        public event Action FrameReady;
        public event Action Stopped;

        private VisionGrabber() { }

        // Loads the GenTL producer and opens grabber 0. On failure returns null
        // and says why, with what the board and camera discovery found.
        public static VisionGrabber Open(out string strError)
        {
            strError = "";
            VisionGrabber v = new VisionGrabber();

            try
            {
                v.gentl = new EGenTL();
            }
            catch (Exception ex)
            {
                strError = CLanguage.Text("Failed to load the GenTL producer (coaxlink.cti). Check that eGrabber is installed.")
                         + "\n" + ex.Message;
                v.Dispose();
                return null;
            }

            try
            {
                v.grabber = new EGrabber(v.gentl);
            }
            catch (Exception ex)
            {
                if (v.grabber != null) v.grabber.Dispose();
                v.grabber = null;
                strError = CLanguage.Text("Could not open the frame grabber.") + "\n" + v.Diagnostics() + "\n" + ex.Message;
                v.Dispose();
                return null;
            }

            v.ClearLeftoverScan();

            try
            {
                v.grabber.ReallocBuffers((ulong)v.BufferCount, 0);
                v.ReadGeometry();
                try { v.DeviceName = v.grabber.Remote.Get<string>("DeviceModelName"); } catch (Exception) { v.DeviceName = ""; }
            }
            catch (Exception ex)
            {
                strError = CLanguage.Text("The frame grabber was opened but the buffers could not be allocated.") + "\n" + ex.Message;
                v.Dispose();
                return null;
            }

            return v;
        }

        private void ReadGeometry()
        {
            try { CameraWidth = (int)grabber.Width; } catch (Exception) { CameraWidth = 0; }
            try { CameraHeight = (int)grabber.Height; } catch (Exception) { CameraHeight = 0; }
            try { PixelFormat = grabber.PixelFormat ?? ""; } catch (Exception) { PixelFormat = ""; }
        }

        // What the board and camera discovery finds; only while no grabber is
        // open, since the discovery holds the interface and device lists.
        private string Diagnostics()
        {
            if (gentl == null) return CLanguage.Text("GenTL producer was not loaded.");

            try
            {
                using (EGrabberDiscovery discovery = new EGrabberDiscovery(gentl))
                {
                    discovery.Discover(true);

                    int nIf = discovery.InterfaceCount;
                    int nCam = discovery.CameraCount;
                    int nDev = 0;
                    for (int i = 0; i < nIf; i++) nDev += discovery.GetDeviceCount(i);

                    string s = CLanguage.Format("Detected: {0} board(s), {1} device(s), {2} camera(s).", nIf, nDev, nCam);
                    if (nIf == 0)
                        s += "\n" + CLanguage.Text("No frame grabber board was found. Check the PCIe slot and the Coaxlink driver.");
                    else if (nCam == 0)
                        s += "\n" + CLanguage.Text("The board is present but no camera answers over CoaXPress. Check the camera power (PoCXP needs the board's auxiliary power), the cable at both ends, and that the camera has finished booting.");
                    return s;
                }
            }
            catch (Exception ex)
            {
                return CLanguage.Format("Diagnostics unavailable: {0}", ex.Message);
            }
        }

        // GRAB: nFrames = 0, until FREEZE. SNAP: nFrames = 1.
        public bool Start(int nFrames)
        {
            if (grabber == null || bGrabbing) return false;

            Interlocked.Exchange(ref nReceived, 0);
            Interlocked.Exchange(ref nDisplayed, 0);
            Interlocked.Exchange(ref nRejected, 0);
            lock (frameLock) strLastError = "";
            Interlocked.Exchange(ref nFramePending, 0);
            Interlocked.Exchange(ref nFirstFrame, 1);

            bStopRequest = false;
            bGrabbing = true;
            ulong count = nFrames > 0 ? (ulong)nFrames : ulong.MaxValue;
            worker = new Thread(() => Run(count)) { IsBackground = true, Name = "VisionGrabber" };
            worker.Start();
            return true;
        }

        // FREEZE. Waits for the worker, which stops the grabber itself.
        public void Stop()
        {
            Thread t = worker;
            if (t == null) return;
            bStopRequest = true;
            if (Thread.CurrentThread != t) t.Join(3000);
            worker = null;
        }

        private void Run(ulong count)
        {
            bool bStarted = false;
            try
            {
                grabber.Start(count, true);
                bStarted = true;

                ulong nGot = 0;
                while (!bStopRequest && nGot < count)
                {
                    try
                    {
                        using (ScopedBuffer buffer = new ScopedBuffer(grabber, PopTimeoutMs))
                        {
                            nGot++;
                            OnBuffer(buffer, count == 1);
                        }
                    }
                    catch (GenTLError ex) when (ex.GcError == GC_ERROR.GC_ERR_TIMEOUT)
                    {
                        // no frame within the timeout; look at the stop request again
                    }
                }
            }
            catch (GenTLError ex) when (ex.GcError == GC_ERROR.GC_ERR_ABORT)
            {
                // the acquisition was stopped under the pop
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
            }
            finally
            {
                if (bStarted)
                {
                    try { grabber.Stop(); } catch (Exception ex) { SetError(ex.Message); }
                }
                bGrabbing = false;
                Action h = Stopped;
                if (h != null) h();
            }
        }

        private void OnBuffer(ScopedBuffer buffer, bool bSnap)
        {
            Interlocked.Increment(ref nReceived);
            try
            {
                // The first frame after a start and the frame of a SNAP always
                // go through. Otherwise skip the frame while the screen has not
                // taken the last one, or within the display interval: the
                // screen always reads the newest frame, so converting this one
                // would only cost the grabber thread time.
                bool bMustShow = Interlocked.Exchange(ref nFirstFrame, 0) != 0 || bSnap;
                int nNow = Environment.TickCount;
                if (!bMustShow)
                {
                    if (Interlocked.CompareExchange(ref nFramePending, 0, 0) != 0) return;
                    if (DisplayIntervalMs > 0 && unchecked(nNow - nTickLastShown) < DisplayIntervalMs) return;
                }
                nTickLastShown = nNow;

                // BufferInfo is the variant that is right for line scan and TDI
                // streams too: the line count is the delivered height there.
                BufferInfo info = buffer.GetInfo();
                long nWidth = (long)info.Width;
                long nPitch = (long)info.LinePitch;
                long nHeight = (long)info.DeliveredHeight;
                int nBpp = (int)info.BitsPerPixel;

                long nFilled = 0;
                try { nFilled = (long)buffer.GetInfo<ulong>(BUFFER_INFO_CMD.BUFFER_INFO_SIZE_FILLED); } catch (Exception) { nFilled = 0; }
                if (nFilled == 0) nFilled = (long)info.Size;

                if (nWidth == 0) nWidth = CameraWidth;
                // The configured height when the buffer holds that many lines:
                // the delivered height can vary a little on TDI streams, and a
                // height changing every frame makes the view flicker and re-fit.
                //
                // Against the buffer in use, not against the camera's Height.
                // This used to read CameraHeight, which is 100 on this machine,
                // so a scan buffer holding 24,673 lines satisfied
                // "nFilled >= nPitch * 100" on its first hundred lines and had
                // its height rewritten to 100. StoreFrame then copied a hundred
                // lines and threw the rest away - every scan came back 100 lines
                // tall, whatever the recipe asked for.
                long nExpect = ExpectedBufferLines;
                if (nPitch > 0 && nExpect > 0 && nFilled >= nPitch * nExpect) nHeight = nExpect;
                if (nHeight == 0 && nPitch > 0) nHeight = nFilled / nPitch;

                string strFormat = string.IsNullOrEmpty(info.PixelFormat) ? "?" : info.PixelFormat;
                lock (frameLock) strLastFormat = string.Format("{0}x{1} {2}", nWidth, nHeight, strFormat);

                string strReason;
                bool bOk = StoreFrame(info.BasePtr, nWidth, nHeight, nPitch, nBpp, strFormat, nFilled, bSnap, out strReason);
                if (!bOk)
                {
                    // Packed and colour formats: let the eGrabber converter
                    // make Mono8 of them.
                    string strConvert;
                    if (StoreConverted(buffer, out strConvert))
                    {
                        bOk = true;
                        strReason = "";
                    }
                    else if (strConvert.Length > 0)
                    {
                        strReason += " / " + strConvert;
                    }
                }

                if (bOk)
                {
                    Interlocked.Increment(ref nDisplayed);
                    SetError(strReason);
                    if (Interlocked.Exchange(ref nFramePending, 1) == 0)
                    {
                        Action h = FrameReady;
                        if (h != null) h();
                    }
                }
                else
                {
                    Interlocked.Increment(ref nRejected);
                    SetError(strReason);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref nRejected);
                SetError(ex.Message);
            }
        }

        // The bits a pixel value uses. The library reports the size of the
        // container, 16 for Mono10, Mono12 and Mono14 alike, so the depth comes
        // from the format name. Shifting a 12 bit value down by 16 - 8 left it
        // at 15 or less: the image came up black.
        internal static int SignificantBits(string strFormat, int nContainerBits)
        {
            if (strFormat != null && strFormat.StartsWith("Mono", StringComparison.OrdinalIgnoreCase))
            {
                int n = 0;
                for (int i = 4; i < strFormat.Length && char.IsDigit(strFormat[i]); i++) n = n * 10 + (strFormat[i] - '0');
                if (n >= 8 && n <= nContainerBits) return n;
            }
            return nContainerBits;
        }

        // One delivered buffer into the latest frame as 8 bit packed grey.
        // 9..16 bit mono (LSB aligned 16 bit words) is shifted down to 8 bit.
        // A buffer that came up short is shown with the missing lines blank.
        // With bKeepRaw those words are kept as well, for SAVE IMAGE as TIFF;
        // without the memory for it the frame is still shown.
        private unsafe bool StoreFrame(IntPtr pBase, long nWidth, long nHeight, long nPitch, int nBpp,
                                       string strFormat, long nAvailable, bool bKeepRaw, out string strReason)
        {
            strReason = "";
            if (pBase == IntPtr.Zero || nWidth <= 0 || nHeight <= 0)
            {
                strReason = string.Format("buffer reported no image data ({0}x{1})", nWidth, nHeight);
                return false;
            }

            int bpp = nBpp > 0 ? nBpp : 8;
            long nBytesPerPixel = (bpp + 7) / 8;
            if (nPitch == 0) nPitch = nWidth * nBytesPerPixel;

            if (nPitch < nWidth * nBytesPerPixel)
            {
                strReason = string.Format("unsupported packed pixel format ({0} bpp, line pitch {1} for {2} px)", bpp, nPitch, nWidth);
                return false;
            }
            if (bpp > 16)
            {
                strReason = string.Format("unsupported pixel depth ({0} bpp), only 8..16 bit mono is displayed", bpp);
                return false;
            }

            long nLines = nAvailable / nPitch;
            if (nLines == 0)
            {
                strReason = string.Format("buffer too short: {0} bytes for a {1} byte line", nAvailable, nPitch);
                return false;
            }
            long nCopy = Math.Min(nLines, nHeight);
            if (nCopy < nHeight) strReason = string.Format("partial frame: {0} of {1} lines", nCopy, nHeight);

            int w = (int)nWidth, h = (int)nHeight;
            lock (frameLock)
            {
                if (latestFrame.Length != w * h) latestFrame = new byte[w * h];

                fixed (byte* pDst0 = latestFrame)
                {
                    byte* pSrc0 = (byte*)pBase;
                    if (nBytesPerPixel == 1)
                    {
                        for (long y = 0; y < nCopy; y++)
                            Buffer.MemoryCopy(pSrc0 + y * nPitch, pDst0 + y * w, w, w);
                    }
                    else
                    {
                        int nShift = SignificantBits(strFormat, bpp) - 8;
                        for (long y = 0; y < nCopy; y++)
                        {
                            ushort* pRow = (ushort*)(pSrc0 + y * nPitch);
                            byte* pDst = pDst0 + y * w;
                            for (int x = 0; x < w; x++)
                            {
                                int v = pRow[x] >> nShift;
                                pDst[x] = v > 255 ? (byte)255 : (byte)v;
                            }
                        }
                    }
                    for (long y = nCopy; y < h; y++)
                    {
                        byte* pDst = pDst0 + y * w;
                        for (int x = 0; x < w; x++) pDst[x] = 0;
                    }
                }

                latestRaw = null;
                if (bKeepRaw && nBytesPerPixel == 2)
                {
                    try { latestRaw = CopyRaw(pBase, w, h, nPitch, nCopy, SignificantBits(strFormat, bpp)); }
                    catch (OutOfMemoryException) { strReason = "not enough memory to keep the original values, TIFF will be 8 bit"; }
                }
                spareRaw = null;

                nLatestWidth = w;
                nLatestHeight = h;
                bFrameReady = true;
            }
            return true;
        }

        private unsafe VisionRaw CopyRaw(IntPtr pBase, int w, int h, long nPitch, long nLines, int nBits)
        {
            VisionRaw r = spareRaw;
            spareRaw = null;
            if (r == null || r.Pixels.Length != w * h) r = new VisionRaw { Pixels = new ushort[w * h] };
            r.Width = w;
            r.Height = h;
            r.Bits = nBits;

            fixed (ushort* pDst = r.Pixels)
            {
                for (long y = 0; y < nLines; y++)
                    Buffer.MemoryCopy((byte*)pBase + y * nPitch, pDst + y * w, w * 2L, w * 2L);
            }
            Array.Clear(r.Pixels, (int)(nLines * w), (int)((h - nLines) * w));
            return r;
        }

        // The screen no longer needs this image's values; the next scan takes
        // the array over instead of a second one being allocated.
        public void ReturnRaw(VisionRaw raw)
        {
            lock (frameLock) spareRaw = raw;
        }

        private unsafe bool StoreConverted(ScopedBuffer buffer, out string strReason)
        {
            strReason = "";
            try
            {
                using (ConvertedBuffer cb = buffer.Convert("Mono8"))
                {
                    int w = cb.Width, h = cb.Height, nPitch = cb.LinePitch > 0 ? cb.LinePitch : cb.Width;
                    if (w <= 0 || h <= 0 || cb.Pixels == IntPtr.Zero) return false;

                    lock (frameLock)
                    {
                        if (latestFrame.Length != w * h) latestFrame = new byte[w * h];
                        fixed (byte* pDst0 = latestFrame)
                        {
                            byte* pSrc0 = (byte*)cb.Pixels;
                            for (int y = 0; y < h; y++)
                                Buffer.MemoryCopy(pSrc0 + (long)y * nPitch, pDst0 + (long)y * w, w, w);
                        }
                        latestRaw = spareRaw = null;
                        nLatestWidth = w;
                        nLatestHeight = h;
                        bFrameReady = true;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                strReason = "Mono8 conversion: " + ex.Message;
                return false;
            }
        }

        // The screen takes the latest frame. The arrays are swapped, not
        // copied: the caller's previous array comes back for reuse. raw is the
        // frame's original values, or null when there are none.
        public bool TakeFrame(ref byte[] frame, ref VisionRaw raw, out int nWidth, out int nHeight)
        {
            Interlocked.Exchange(ref nFramePending, 0);
            lock (frameLock)
            {
                nWidth = nLatestWidth;
                nHeight = nLatestHeight;
                if (!bFrameReady) return false;

                byte[] t = frame ?? new byte[0];
                frame = latestFrame;
                // a scan's 300 MB is no use to a GRAB, nor the other way round
                latestFrame = t.Length == frame.Length ? t : new byte[0];
                raw = latestRaw;
                latestRaw = null;
                bFrameReady = false;
                return true;
            }
        }

        // Grabber side only: the number of buffers in the ring. The camera
        // geometry is read again, never written.
        public bool SetBufferCount(int nCount, out string strError)
        {
            strError = "";
            if (grabber == null || bGrabbing) return false;
            try
            {
                grabber.ReallocBuffers((ulong)nCount, 0);
                BufferCount = nCount;
                ReadGeometry();
                return true;
            }
            catch (Exception ex)
            {
                strError = ex.Message;
                return false;
            }
        }

        // ---------------------------------------------------------------------
        // scan link (grabber side only)

        // A grabber feature as it was before the program changed it, and the
        // module it lives on.
        private sealed class GrabberOriginal
        {
            public string Name;
            public string Value;
            public int Module;      // 0 Device, 1 Interface, 2 Stream
        }

        private readonly System.Collections.Generic.List<GrabberOriginal> deviceOriginals =
            new System.Collections.Generic.List<GrabberOriginal>();
        private long nOriginalBufferHeight = -1;

        // The board keeps BufferHeight and ScanLength after the program ends.
        // A run that ended with a scan's buffer still set (the program closed
        // or stopped before RestoreBuffer could run) left them at the scan's
        // ~25,000 lines, and the next run took those for the originals: every
        // GRAB then came as a 25,000 line frame of one line repeated, and no
        // restore could bring the 256 line live frame back. A value that big
        // is a scan's, never a live frame's, so it is put back to what the
        // board had before any scan: BufferHeight 256, ScanLength 512.
        private const long MaxLiveLines = 4096;
        private const long LiveBufferHeight = 256;
        private const long LiveScanLength = 512;

        // What ClearLeftoverScan found and put back, for the log; empty if
        // nothing was left over.
        public string OpenNote { get; private set; } = "";

        private void ClearLeftoverScan()
        {
            string strWhy;
            long n;
            if (TryGetLong("stream", "BufferHeight", out n) && n > MaxLiveLines)
            {
                if (TrySetLong("stream", "BufferHeight", LiveBufferHeight, out strWhy))
                    OpenNote += string.Format("BufferHeight {0} left by an earlier scan, set back to {1}. ", n, LiveBufferHeight);
                else
                    OpenNote += string.Format("BufferHeight {0} left by an earlier scan, could not be set back: {1} ", n, strWhy);
            }
            foreach (string m in new[] { "stream", "device" })
            {
                if (!TryGetLong(m, "ScanLength", out n)) continue;
                if (n > MaxLiveLines)
                {
                    if (TrySetLong(m, "ScanLength", LiveScanLength, out strWhy))
                        OpenNote += string.Format("ScanLength {0} left by an earlier scan, set back to {1}.", n, LiveScanLength);
                    else
                        OpenNote += string.Format("ScanLength {0} left by an earlier scan, could not be set back: {1}", n, strWhy);
                }
                break;
            }
        }

        // A grabber feature lives on the Device module (camera and cycle
        // control: CameraControlMethod, CycleTriggerSource, ...) or on the
        // Interface module, which the board's I/O belongs to (I/O Toolbox:
        // LineInputToolSelector, LineInputToolSource, ...). Writing every
        // wiring feature to the Device module got wiring A refused with
        // GENAPI_ERR_NODE_NOT_FOUND on LineInputToolSelector. So the feature
        // is looked for on the Device module first and then on the Interface
        // module, and the value it had is remembered with the module it came
        // from. The line scan controls (ScanLength, StartOfScanTriggerSource)
        // sit on the Stream module on some firmware, so that is tried last.
        // The Device module's error is the one reported when none has it.
        private GrabberOriginal ReadGrabberFeature(string strName)
        {
            try
            {
                return new GrabberOriginal { Name = strName, Value = grabber.Device.Get<string>(strName), Module = 0 };
            }
            catch (Exception exDevice)
            {
                try { return new GrabberOriginal { Name = strName, Value = grabber.Interface.Get<string>(strName), Module = 1 }; }
                catch (Exception) { }
                try { return new GrabberOriginal { Name = strName, Value = grabber.Stream.Get<string>(strName), Module = 2 }; }
                catch (Exception) { }
                throw exDevice;
            }
        }

        private void WriteGrabberFeature(GrabberOriginal where, string strValue)
        {
            if (where.Module == 1) grabber.Interface.Set<string>(where.Name, strValue);
            else if (where.Module == 2) grabber.Stream.Set<string>(where.Name, strValue);
            else grabber.Device.Set<string>(where.Name, strValue);
        }

        // Back to the remembered values, last first; each one tried on its own.
        private void RestoreGrabberFeatures(System.Collections.Generic.List<GrabberOriginal> originals)
        {
            for (int i = originals.Count - 1; i >= 0; i--)
            {
                try { WriteGrabberFeature(originals[i], originals[i].Value); } catch (Exception) { }
            }
            originals.Clear();
        }

        // Applies "Feature=Value" pairs in order, remembering each feature's
        // first value in originals. On a refusal everything this call changed
        // is put back at once, so a half applied wiring is never left on the
        // board: wiring A refused after CameraControlMethod=RC used to leave
        // the grabber in RC, and nothing restored it when the link went off.
        private bool ApplyGrabberFeatures(System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> features,
                                          System.Collections.Generic.List<GrabberOriginal> originals,
                                          out string strError)
        {
            strError = "";
            int nBefore = originals.Count;
            var changedHere = new System.Collections.Generic.List<GrabberOriginal>();

            foreach (var f in features)
            {
                try
                {
                    GrabberOriginal where = originals.Find(o => o.Name == f.Key);
                    if (where == null)
                    {
                        where = ReadGrabberFeature(f.Key);
                        originals.Add(where);
                        changedHere.Add(where);
                    }
                    WriteGrabberFeature(where, f.Value);
                }
                catch (Exception ex)
                {
                    strError = string.Format("{0}={1}: {2}", f.Key, f.Value, ex.Message);
                    // only what this call added; anything set before it stays
                    RestoreGrabberFeatures(changedHere);
                    originals.RemoveRange(nBefore, originals.Count - nBefore);
                    return false;
                }
            }
            return true;
        }

        public bool IsScanBuffer { get; private set; }

        // How many lines the CURRENT buffer was allocated for.
        //
        // Not the camera's Height. A scan sets the stream's BufferHeight to the
        // scan's line count, which is deliberately far taller than the camera's
        // own Height, and the delivered height has to be read against the buffer
        // that is actually in use.
        private long nScanBufferLines;

        private long ExpectedBufferLines
        {
            get { return (IsScanBuffer && nScanBufferLines > 0) ? nScanBufferLines : CameraHeight; }
        }

        // Grabber features for the trigger wiring (Device or Interface module,
        // see ReadGrabberFeature), as "Feature=Value" pairs applied in order.
        // The value each one had first is remembered for RestoreDeviceFeatures;
        // a refusal puts back what this call changed. The camera is not written.
        public bool SetDeviceFeatures(System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> features,
                                      out string strError)
        {
            strError = "";
            if (grabber == null || bGrabbing) { strError = "grabber busy or closed"; return false; }
            return ApplyGrabberFeatures(features, deviceOriginals, out strError);
        }

        // ---------------------------------------------------------------------
        // live mode
        //
        // The one exception to "the camera is not written". A GRAB or SNAP of
        // its own needs lines, and with the camera waiting for an external line
        // trigger (wiring B, the encoder pulses straight into the camera) there
        // are none unless a scan is running: the live image stayed black with
        // "Received 0". So for a GRAB / SNAP the camera (and, if configured,
        // the grabber) gets the features in [VISION] LIVE CAMERA FEATURES /
        // LIVE GRABBER FEATURES - by default TriggerMode=Off, free run - and
        // every one goes back to the value it had as soon as the acquisition
        // ends, and before a scan is armed. Never while grabbing: a camera may
        // refuse a trigger change with its acquisition running.
        private readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> liveRemoteOriginals =
            new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
        private readonly System.Collections.Generic.List<GrabberOriginal> liveDeviceOriginals =
            new System.Collections.Generic.List<GrabberOriginal>();

        public bool IsLiveMode { get { return liveRemoteOriginals.Count > 0 || liveDeviceOriginals.Count > 0; } }

        public bool SetLiveFeatures(System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> camera,
                                    System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> device,
                                    out string strError)
        {
            strError = "";
            if (grabber == null || bGrabbing) { strError = "grabber busy or closed"; return false; }

            string strGrabberError;
            if (!ApplyGrabberFeatures(device, liveDeviceOriginals, out strGrabberError))
            {
                strError = "grabber " + strGrabberError;
                RestoreLiveFeatures();
                return false;
            }
            foreach (var f in camera)
            {
                try
                {
                    if (!liveRemoteOriginals.Exists(o => o.Key == f.Key))
                        liveRemoteOriginals.Add(new System.Collections.Generic.KeyValuePair<string, string>(f.Key, grabber.Remote.Get<string>(f.Key)));
                    grabber.Remote.Set<string>(f.Key, f.Value);
                }
                catch (Exception ex)
                {
                    strError = CLanguage.Format("camera {0}={1}: {2}", f.Key, f.Value, ex.Message);
                    RestoreLiveFeatures();
                    return false;
                }
            }
            return true;
        }

        // ---------------------------------------------------------------------
        // event counters
        //
        // A scan that comes back short says only "no image": the buffer never
        // filled, and nothing told how far it got - so a camera that took no
        // trigger at all and an input too slow for the line rate looked the
        // same. The Coaxlink counts its events (pulses at an I/O Toolbox
        // input, triggers sent to the camera, scans started, cycles lost...)
        // behind EventSelector / EventCount on each module. The names are not
        // assumed: whatever EventSelector lists on this board is read, before
        // and after a scan, and the difference says where the lines stopped.
        public System.Collections.Generic.Dictionary<string, long> ReadEventCounters()
        {
            var d = new System.Collections.Generic.Dictionary<string, long>();
            if (grabber == null) return d;
            ReadModuleCounters("Device", d,
                f => grabber.Device.Available(f), f => grabber.Device.EnumEntries(f, true),
                f => grabber.Device.Get<string>(f), (f, v) => grabber.Device.Set<string>(f, v),
                f => grabber.Device.Get<long>(f));
            ReadModuleCounters("Interface", d,
                f => grabber.Interface.Available(f), f => grabber.Interface.EnumEntries(f, true),
                f => grabber.Interface.Get<string>(f), (f, v) => grabber.Interface.Set<string>(f, v),
                f => grabber.Interface.Get<long>(f));
            ReadModuleCounters("Stream", d,
                f => grabber.Stream.Available(f), f => grabber.Stream.EnumEntries(f, true),
                f => grabber.Stream.Get<string>(f), (f, v) => grabber.Stream.Set<string>(f, v),
                f => grabber.Stream.Get<long>(f));
            return d;
        }

        private static void ReadModuleCounters(string strModule, System.Collections.Generic.Dictionary<string, long> d,
                                               Func<string, bool> available, Func<string, string[]> entries,
                                               Func<string, string> getString, Action<string, string> setString,
                                               Func<string, long> getLong)
        {
            try
            {
                if (!available("EventSelector") || !available("EventCount")) return;
                string strWas = getString("EventSelector");
                foreach (string e in entries("EventSelector"))
                {
                    try
                    {
                        setString("EventSelector", e);
                        d[strModule + "." + e] = getLong("EventCount");
                    }
                    catch (Exception) { }
                }
                try { setString("EventSelector", strWas); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        // The counters that moved between two readings, as "Module.Event +n",
        // or "" when there is nothing to compare.
        public static string EventCounterChanges(System.Collections.Generic.Dictionary<string, long> before,
                                                 System.Collections.Generic.Dictionary<string, long> after)
        {
            if (before == null || after == null || after.Count == 0) return "";
            var parts = new System.Collections.Generic.List<string>();
            foreach (var kv in after)
            {
                long nWas;
                if (!before.TryGetValue(kv.Key, out nWas)) continue;
                long nDelta = kv.Value - nWas;
                if (nDelta != 0) parts.Add(string.Format("{0} {1:+#,0;-#,0}", kv.Key, nDelta));
            }
            return parts.Count > 0 ? string.Join(", ", parts) : CLanguage.Text("no grabber event counted");
        }

        // ---------------------------------------------------------------------
        // camera internal trigger (method A)
        //
        // For one scan: the camera on its own line rate (free run), the
        // grabber sending it no triggers and starting the scan on the first
        // pulse at its input. Kept in the same lists as live mode, so it goes
        // back by the same RestoreLiveFeatures - when the scan's acquisition
        // ends (AcquisitionEnded), on a cancel, a disconnect and at exit. The
        // line rate is a number, not a string, so it is kept on its own.
        private string strLineRateFeature = "";
        private double dOriginalLineRate;

        public bool IsInternalScan { get; private set; }

        public bool SetScanInternalTrigger(System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> camera,
                                           string strRateFeature, double dRateHz,
                                           System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> device,
                                           out string strError)
        {
            strError = "";
            if (grabber == null || bGrabbing) { strError = "grabber busy or closed"; return false; }
            if (dRateHz <= 0.0) { strError = "no line rate from SEQ - SET the recipe first"; return false; }

            if (!SetLiveFeatures(camera, device, out strError)) return false;

            if (strRateFeature.Length > 0)
            {
                try
                {
                    double dWas = grabber.Remote.Get<double>(strRateFeature);
                    grabber.Remote.Set<double>(strRateFeature, dRateHz);
                    strLineRateFeature = strRateFeature;
                    dOriginalLineRate = dWas;
                    double dNow = grabber.Remote.Get<double>(strRateFeature);
                    AddNote(CLanguage.Format("camera {0} {1:F1} Hz", strRateFeature, dNow));
                    // A camera clamps a rate it cannot run at instead of
                    // refusing it, and the pitch would then be wrong by that
                    // much on every line.
                    if (Math.Abs(dNow - dRateHz) > Math.Max(1.0, dRateHz * 0.001))
                    {
                        strError = CLanguage.Format("The camera took {0} = {1:F1} Hz instead of {2:F1} Hz.", strRateFeature, dNow, dRateHz);
                        RestoreLiveFeatures();
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    strError = CLanguage.Format("camera {0}={1:F1}: {2}", strRateFeature, dRateHz, ex.Message);
                    RestoreLiveFeatures();
                    return false;
                }
            }
            IsInternalScan = true;
            AddNote(CLanguage.Text("camera internal trigger"));
            return true;
        }

        // The camera first, then the grabber, each last first.
        public void RestoreLiveFeatures()
        {
            if (grabber == null || bGrabbing) return;
            IsInternalScan = false;
            if (strLineRateFeature.Length > 0)
            {
                try { grabber.Remote.Set<double>(strLineRateFeature, dOriginalLineRate); }
                catch (Exception ex) { SetError(CLanguage.Format("Could not put the camera's {0} back to {1}: {2}", strLineRateFeature, dOriginalLineRate, ex.Message)); }
                strLineRateFeature = "";
            }
            for (int i = liveRemoteOriginals.Count - 1; i >= 0; i--)
            {
                try { grabber.Remote.Set<string>(liveRemoteOriginals[i].Key, liveRemoteOriginals[i].Value); }
                catch (Exception ex) { SetError(CLanguage.Format("Could not put the camera's {0} back to {1}: {2}", liveRemoteOriginals[i].Key, liveRemoteOriginals[i].Value, ex.Message)); }
            }
            liveRemoteOriginals.Clear();
            RestoreGrabberFeatures(liveDeviceOriginals);
        }

        // Back to what the grabber had before SetDeviceFeatures, last first,
        // each on the module it was read from.
        public void RestoreDeviceFeatures()
        {
            if (grabber == null || bGrabbing) return;
            RestoreGrabberFeatures(deviceOriginals);
        }

        // What the scan setup did to the grabber, one entry per feature, for
        // the scan status. A scan that comes back short is only diagnosable if
        // this is on the screen beside it.
        public string ScanSetupNote { get; private set; }

        private void AddNote(string strWhat)
        {
            if (ScanSetupNote.Length > 0) ScanSetupNote += ", ";
            ScanSetupNote += strWhat;
        }

        // ScanLength lives on a different Coaxlink module depending on the
        // firmware, so it is looked for on both rather than assumed onto one.
        private bool TryGetLong(string strModule, string strName, out long nValue)
        {
            nValue = 0;
            try
            {
                nValue = (strModule == "stream") ? grabber.Stream.Get<long>(strName)
                                                 : grabber.Device.Get<long>(strName);
                return true;
            }
            catch (Exception) { return false; }
        }

        private bool TrySetLong(string strModule, string strName, long nValue, out string strWhy)
        {
            strWhy = "";
            try
            {
                if (strModule == "stream") grabber.Stream.Set<long>(strName, nValue);
                else                       grabber.Device.Set<long>(strName, nValue);
                return true;
            }
            catch (Exception ex) { strWhy = ex.Message; return false; }
        }

        // The grabber's line scan controller closes a scan after ScanLength
        // lines, whatever BufferHeight holds. It sat at 512 while BufferHeight
        // was the scan's 24,673, so every scan came back as a 512 line strip
        // and the camera took the blame for days. ScanLength is the recipe's
        // line count for the same reason BufferHeight is.
        private long nOriginalScanLength = -1;
        private string strScanLengthModule = "";

        private bool SetScanLength(int nLines, out string strError)
        {
            strError = "";

            string strModule;
            long nWas;
            if (TryGetLong("stream", "ScanLength", out nWas)) strModule = "stream";
            else if (TryGetLong("device", "ScanLength", out nWas)) strModule = "device";
            else { AddNote("grabber has no ScanLength"); return true; }

            if (nWas == nLines) return true;

            string strWhy;
            if (!TrySetLong(strModule, "ScanLength", nLines, out strWhy))
            {
                strError = CLanguage.Format("The grabber refused ScanLength = {0:N0}; it is still {1:N0}, so every scan would end after {1:N0} lines.",
                                            nLines, nWas) + "\n" + strWhy;
                return false;
            }

            if (nOriginalScanLength < 0) { nOriginalScanLength = nWas > MaxLiveLines ? LiveScanLength : nWas; strScanLengthModule = strModule; }

            long nNow;
            if (TryGetLong(strModule, "ScanLength", out nNow) && nNow != nLines)
            {
                strError = CLanguage.Format("The grabber took ScanLength = {0:N0} instead of {1:N0}, so every scan would end after {0:N0} lines.",
                                            nNow, nLines);
                return false;
            }

            AddNote(CLanguage.Format("ScanLength {0:N0} -> {1:N0}", nWas, nLines));
            return true;
        }

        private void RestoreScanLength()
        {
            if (nOriginalScanLength < 0) return;
            string strWhy;
            TrySetLong(strScanLengthModule, "ScanLength", nOriginalScanLength, out strWhy);
            nOriginalScanLength = -1;
            strScanLengthModule = "";
        }

        // The camera's own Height, read and reported, never written.
        //
        // On this camera it is 1 and read only: in TDI line mode it sends one
        // line per trigger and the frame is the grabber's to end. Writing it
        // was refused outright (GENAPI_ERR_ACCESS_READ_ONLY) and would have
        // been meaningless if it had not been.
        //
        // It is still worth a look. A camera switched to an area mode reports
        // a Height of its sensor's rows instead, and then it does end frames
        // on its own - which is the fault this whole path exists for. So when
        // it reads as anything but one line, say so.
        private void NoteCameraHeight()
        {
            long nHeight;
            try { nHeight = grabber.Remote.Get<long>("Height"); }
            catch (Exception) { return; }

            if (nHeight > 1)
                AddNote(CLanguage.Format("camera Height is {0:N0}, not 1 - is it still in a line mode?", nHeight));
        }

        // One buffer = one scan: the stream's BufferHeight set to the scan's
        // line count, two buffers. Line scan firmware only; area scan firmware
        // has no BufferHeight.
        public bool SetScanBuffer(int nLines, out string strError)
        {
            strError = "";
            if (grabber == null || bGrabbing) { strError = "grabber busy or closed"; return false; }

            ScanSetupNote = "";

            NoteCameraHeight();

            // What decides how long a scan is, before anything is allocated:
            // a refusal then leaves the buffers untouched.
            if (!SetScanLength(nLines, out strError)) return false;

            try
            {
                if (nOriginalBufferHeight < 0)
                {
                    nOriginalBufferHeight = grabber.Stream.Get<long>("BufferHeight");
                    if (nOriginalBufferHeight > MaxLiveLines) nOriginalBufferHeight = LiveBufferHeight;
                }
                grabber.Stream.Set<long>("BufferHeight", nLines);
                grabber.ReallocBuffers(2, 0);
                nScanBufferLines = nLines;
                IsScanBuffer = true;
                return true;
            }
            catch (Exception ex)
            {
                RestoreScanLength();
                strError = "BufferHeight " + nLines + ": " + ex.Message;
                return false;
            }
        }

        // The buffers as they were before the scan link: the original
        // BufferHeight and BufferCount buffers.
        public void RestoreBuffer()
        {
            if (grabber == null || bGrabbing) return;
            if (!IsScanBuffer && nOriginalScanLength < 0) return;

            // The scan length too, so leaving the scan link does not leave the
            // grabber set up for a scan that is over.
            RestoreScanLength();

            if (IsScanBuffer)
            {
                try
                {
                    if (nOriginalBufferHeight >= 0) grabber.Stream.Set<long>("BufferHeight", nOriginalBufferHeight);
                    grabber.ReallocBuffers((ulong)BufferCount, 0);
                }
                catch (Exception ex)
                {
                    SetError(ex.Message);
                }
                IsScanBuffer = false;
                nScanBufferLines = 0;
            }
            ReadGeometry();
        }

        private void SetError(string s)
        {
            lock (frameLock) strLastError = s ?? "";
        }

        public void Dispose()
        {
            Stop();
            // the board keeps its settings after this program, so hand it back
            // as it was found - the camera too, if a GRAB changed it
            RestoreLiveFeatures();
            RestoreBuffer();
            RestoreDeviceFeatures();
            if (grabber != null)
            {
                try { grabber.Dispose(); } catch (Exception) { }
                grabber = null;
            }
            if (gentl != null)
            {
                try { gentl.Dispose(); } catch (Exception) { }
                gentl = null;
            }
        }
    }
}
