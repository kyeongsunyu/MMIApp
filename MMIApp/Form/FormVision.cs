using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Forms;

namespace MMI
{
    // Auto > VISION (screen 13, engineer level).
    //
    // GrabDemo, the eGrabber (Coaxlink, CoaXPress) line scan viewer, migrated
    // from MFC:
    //   GRAB / SNAP / FREEZE   continuous, one frame, stop
    //   image                  wheel zoom about the cursor, drag to pan,
    //                          double click (or FIT) to fit, pixel value under
    //                          the cursor
    //   profile                grey level along the centre line; SAVE writes it
    //                          as text, one value per line
    //   MTF                    six sections of the centre line; touching the
    //                          values copies them
    //   NEW                    clears the image, the profile and the MTF
    //   LOAD / SAVE IMAGE      BMP (8 bit grey) or TIFF, which keeps the 10 / 12
    //                          bit values of a scan or a SNAP
    //   Buffers                the grabber's buffer ring
    //   SCAN LINK / A / B      the camera takes the lines of a TRIGGER scan,
    //                          trigger wired through the grabber (A) or
    //                          straight into the camera (B); see
    //                          FormVision.Scan.cs
    //
    // The camera settings are not touched: the camera runs as it is set up
    // (see VisionGrabber). Its geometry and pixel format are shown read only.
    //
    // The grabber is opened the first time the screen is shown. Without a
    // board, a camera or the eGrabber runtime the screen stays usable offline
    // (BMP files) and the status says what is missing; CONNECT tries again.
    // Leaving the screen freezes a running GRAB, not an armed scan.
    public partial class FormVision : Form
    {
        // Minimum spacing of the profile and MTF updates during a GRAB.
        private const int AnalysisPeriodMs = 120;
        // How long after GRAB / SNAP before "no frames" is a problem rather
        // than a slow first frame.
        private const int NoFrameWarnMs = 3000;
        // The axis a scan runs on, as FormScanTrigger has it: what the motor
        // strip starts on here.
        private const int ScanTriggerAxis = 0;

        private FormMain frmMain = null;

        private VisionGrabber grabber;
        private bool bTriedOpen;
        // DISCONNECT was pressed: the camera was handed back on purpose.
        private bool bReleased;
        // Why the last GRAB / SNAP could not put the camera in free run.
        private string strLiveError = "";
        private string strOpenError = "";
        private byte[] frame = new byte[0];
        // The original values of the image on the screen, for a TIFF; null
        // when it only exists in 8 bit (Mono8, a GRAB, a BMP).
        private VisionRaw raw;
        private int nTickLastAnalysis;
        private int nTickStart;
        private bool bWaitingFirstFrame;
        // Set by the grabber's thread, cleared by tmrDisplay on the UI thread.
        private volatile bool bFramePending;
        private readonly double[] mtf = new double[VisionAnalysis.Sections];
        private bool bHaveMtf;
        private string strImageSource = "";
        // What the last SCAN START press came back with, shown in the status block.
        private string strScanStartResult = "";
        private bool bScanStartWarn;

        public FormVision()
        {
            InitializeComponent();
            Init();
        }

        public FormVision(FormMain frm)
        {
            InitializeComponent();
            this.frmMain = frm;
            Init();
        }

        private void Init()
        {
            imgView.PixelChanged += ImgView_PixelChanged;
            CLanguage.Changed += (s, e) => { UpdateButtons(); ShowCamera(); ShowStatus(); };
            InitMotorBar();
            InitScanLink();
            UpdateButtons();
            ShowCamera();
            ShowStatus();
        }

        private void FormVision_VisibleChanged(object sender, EventArgs e)
        {
            if (Visible)
            {
                if (!bTriedOpen) Connect();
                // Coming back to this screen: take the current answer rather
                // than wait for the next change of it.
                if (frmMain != null && frmMain.frmScanTrigger != null)
                {
                    ScanStartReadyChanged(frmMain.frmScanTrigger.ScanStartReady);
                }
                tmrStatus.Start();
                tmrDisplay.Start();
            }
            else
            {
                tmrStatus.Stop();
                tmrDisplay.Stop();
                motorBar.Release();
                if (grabber != null && grabber.IsGrabbing && !bScanArmed) Freeze();
            }
        }

        // ---------------------------------------------------------------------
        // motor strip and jog bar
        //
        // The same strip the TRIGGER screen carries, so that the stage can be
        // nudged under the camera and an alarm cleared without leaving the
        // image. It shows the scan axis to begin with; CThreadMain polls
        // whichever axis it is on and calls Render().

        private void InitMotorBar()
        {
            motorBar.PreferredAxis = ScanTriggerAxis;
            motorBar.ExtraBlockReason = JogBlockReason;
        }

        // An armed scan owns the axis: SEQ is about to move it and the camera
        // is waiting for those lines. Everything else is the bar's own business.
        private string JogBlockReason()
        {
            return bScanArmed ? "Not while a scan is armed." : null;
        }

        // ---------------------------------------------------------------------
        // starting a scan
        //
        // START used to sit on the TRIGGER screen, beside SET. That meant leaving
        // VISION to press it - and leaving VISION freezes a running GRAB - so the
        // operator could not watch the image the scan was producing. The recipe
        // is still set on TRIGGER, which still owns the state that decides whether
        // a START is possible; only the press happens here.

        // Called by FormScanTrigger whenever that answer changes: starting a
        // cycle turns it off, DONE or ABORTED turns it back on. No SET is
        // needed in between: START sends the recipe itself when it has to.
        public void ScanStartReadyChanged(bool bReady)
        {
            if (IsHandleCreated && InvokeRequired)
            {
                try { BeginInvoke((Action)(() => ScanStartReadyChanged(bReady))); }
                catch (InvalidOperationException) { }
                return;
            }
            btnScanStart.Enabled = bReady;
            if (!bReady && strScanStartResult.Length > 0 && !bScanArmed)
            {
                strScanStartResult = "";
                ShowStatus();
            }
        }

        private void btnScanStart_Click(object sender, EventArgs e)
        {
            if (frmMain == null || frmMain.frmScanTrigger == null)
            {
                strScanStartResult = CLanguage.Text("Scan: the TRIGGER screen is not available.");
                ShowStatus();
                return;
            }

            string strResult;
            bool bStarted = frmMain.frmScanTrigger.StartScan(out strResult);

            // StartScan paints the TRIGGER screen's own result cell, which nobody
            // is looking at from here, so the same word goes into this screen's
            // status block.
            strScanStartResult = CLanguage.Format("Scan: {0}", strResult);
            bScanStartWarn = !bStarted;
            ShowStatus();
        }

        // TRIGGER's Scan Trigger card in a pop-up: set the recipe, close it, and
        // the image is still there at full size.
        private void btnScanTrigger_Click(object sender, EventArgs e)
        {
            if (frmMain == null || frmMain.frmScanTrigger == null) return;
            frmMain.frmScanTrigger.ShowScanTriggerDialog(this);
        }

        private void btnScanStop_Click(object sender, EventArgs e)
        {
            if (frmMain == null || frmMain.frmScanTrigger == null)
            {
                strScanStartResult = CLanguage.Text("Scan: the TRIGGER screen is not available.");
                ShowStatus();
                return;
            }

            string strResult;
            bool bStopped = frmMain.frmScanTrigger.StopScan(out strResult);

            strScanStartResult = CLanguage.Format("Scan: {0}", strResult);
            bScanStartWarn = !bStopped;
            ShowStatus();
        }

        // ---------------------------------------------------------------------
        // grabber

        private void Connect()
        {
            bTriedOpen = true;
            bReleased = false;
            CloseCamera();

            Cursor = Cursors.WaitCursor;
            try
            {
                string strError;
                grabber = OpenGrabber(out strError);
                strOpenError = grabber == null ? strError : "";
                if (grabber != null && grabber.OpenNote.Length > 0)
                    CThreadMMILog.GetInstance.AddMMILog("[VISION] " + grabber.OpenNote);
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is TypeLoadException || ex is BadImageFormatException)
            {
                // EGrabber.NETFramework.dll or its native part is missing
                grabber = null;
                strOpenError = CLanguage.Text("The eGrabber runtime is not installed on this PC.") + "\n" + ex.Message;
            }
            catch (Exception ex)
            {
                grabber = null;
                strOpenError = ex.Message;
            }
            finally
            {
                Cursor = Cursors.Default;
            }

            if (grabber != null)
            {
                grabber.FrameReady += Grabber_FrameReady;
                grabber.Stopped += Grabber_Stopped;
                txtBufferCount.Text = grabber.BufferCount.ToString();
            }
            bWiringApplied = false;
            RefreshLink();
            UpdateButtons();
            ShowCamera();
            ShowStatus();
        }

        // Separate and not inlined, so that a missing eGrabber assembly fails
        // here, inside Connect's try, and not when Connect itself is compiled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static VisionGrabber OpenGrabber(out string strError)
        {
            return VisionGrabber.Open(out strError);
        }

        // On program exit: the grabber closed and SEQ no longer waiting for it.
        public void Shutdown()
        {
            if (tmrLink != null) tmrLink.Stop();
            CloseCamera();
            if (bSeqTookLink) SendLink(false, 0, 0);
            bSeqTookLink = false;
        }

        // Before a reconnect, and from Shutdown.
        public void CloseCamera()
        {
            if (grabber == null) return;
            grabber.FrameReady -= Grabber_FrameReady;
            grabber.Stopped -= Grabber_Stopped;
            if (bScanArmed) { bScanArmed = false; SendLink(true, 0, 0); }
            grabber.Dispose();
            grabber = null;
            bWiringApplied = false;
        }

        // Raised on the grabber's worker thread. It used to BeginInvoke the
        // repaint, and that is what made the screen look dead while the image
        // went on updating.
        //
        // Windows takes messages off a queue in a fixed order: posted messages
        // first, then WM_PAINT, then WM_TIMER. A BeginInvoke is a posted
        // message, so while frames kept arriving there was always one of them
        // ahead of WM_PAINT and no other control on the screen ever got to
        // repaint - buttons, scroll bars, labels all froze. The image alone
        // stayed live because ShowFrame calls imgView.Update(), which paints it
        // synchronously instead of waiting for its WM_PAINT.
        //
        // Now the frame is only flagged, and a timer draws it. WM_TIMER sits
        // BELOW WM_PAINT in that order, so the rest of the screen repaints
        // first, and WM_TIMER cannot pile up the way posted messages can: if a
        // repaint overruns the interval the frame rate drops instead of the
        // queue growing.
        private void Grabber_FrameReady()
        {
            bFramePending = true;
        }

        private void tmrDisplay_Tick(object sender, EventArgs e)
        {
            if (!bFramePending) return;
            bFramePending = false;
            ShowFrame();
        }

        private void Grabber_Stopped()
        {
            if (IsHandleCreated && !IsDisposed)
            {
                try { BeginInvoke((Action)AcquisitionEnded); } catch (InvalidOperationException) { }
            }
        }

        private void ShowFrame()
        {
            if (grabber == null) return;

            int w, h;
            int nWas = frame.Length;
            if (!grabber.TakeFrame(ref frame, ref raw, out w, out h)) return;

            bWaitingFirstFrame = false;
            strImageSource = CLanguage.Text("camera");
            imgView.Live = grabber.IsGrabbing;
            imgView.SetImage(frame, w, h);
            if (nWas != frame.Length) FreeLargeImage(nWas);
            // paint now: WM_PAINT is the lowest priority message and would
            // keep being put off while frames arrive
            imgView.Update();

            int nNow = Environment.TickCount;
            if (!grabber.IsGrabbing || unchecked(nNow - nTickLastAnalysis) >= AnalysisPeriodMs)
            {
                nTickLastAnalysis = nNow;
                Analyse();
            }
        }

        // A scan image that was let go of is handed back to Windows at once:
        // up to 900 MB with its original values, and the collector does not
        // see that the rest of the PC is short of it.
        private static void FreeLargeImage(int nPixels)
        {
            if (nPixels > 64 * 1024 * 1024) GC.Collect();
        }

        private void AcquisitionEnded()
        {
            // The camera back on its external trigger once a GRAB / SNAP is
            // over. A scan's own acquisition never had live mode on, and while
            // another acquisition is already running this does nothing.
            if (grabber != null) grabber.RestoreLiveFeatures();

            // The frame that ended the acquisition may still be waiting for the
            // display timer, and for a SNAP it is the only one there will be.
            if (bFramePending)
            {
                bFramePending = false;
                ShowFrame();
            }

            // the frame of a SNAP, or the last one of a GRAB, gets its analysis
            // and the still image quality
            imgView.Live = false;
            imgView.Invalidate();
            if (imgView.HasImage) Analyse();
            bWaitingFirstFrame = false;
            if (bScanArmed && grabber != null && grabber.FramesDisplayed > 0) ScanFrameArrived();
            UpdateButtons();
            ShowStatus();
        }

        // Before an acquisition: the values of the image on the screen are
        // given up, so that two scans' worth are never held at once.
        private void DropRaw()
        {
            if (raw != null && grabber != null) grabber.ReturnRaw(raw);
            raw = null;
        }

        private void StartAcquisition(int nFrames)
        {
            if (grabber == null || grabber.IsGrabbing) return;
            // the scan image on the screen is about to be replaced
            strLastScanFile = "";
            DropRaw();
            // a GRAB or SNAP of its own takes frames, not a scan's worth of lines
            grabber.RestoreBuffer();

            // Live mode: the camera waits for an external line trigger, which
            // only a running scan supplies, so for this GRAB / SNAP it is put
            // in free run (see VisionGrabber.SetLiveFeatures). Put back when
            // the acquisition ends. A refusal is shown and the GRAB still runs,
            // in case the camera has a trigger of its own.
            string strLive;
            if (!grabber.SetLiveFeatures(CSystemConfig.ParseFeatures(CSystemConfig.VisionLiveCameraFeatures),
                                         CSystemConfig.ParseFeatures(CSystemConfig.VisionLiveGrabberFeatures),
                                         out strLive))
            {
                strLiveError = CLanguage.Format("Live mode refused: {0}", strLive);
            }
            else
            {
                strLiveError = "";
            }

            if (grabber.Start(nFrames))
            {
                nTickStart = Environment.TickCount;
                bWaitingFirstFrame = true;
            }
            else
            {
                grabber.RestoreLiveFeatures();
            }
            UpdateButtons();
            ShowStatus();
        }

        private void Freeze()
        {
            if (grabber == null) return;
            grabber.Stop();
            if (bScanArmed)
            {
                // SEQ must not scan for a grabber that is no longer taking
                bScanArmed = false;
                SendLink(true, 0, 0);
                strScanResult = CLanguage.Text("Scan: cancelled");
                bScanWarn = true;
            }
            UpdateButtons();
            ShowStatus();
        }

        // ---------------------------------------------------------------------
        // analysis

        private void Analyse()
        {
            byte[] line = VisionAnalysis.CentreLine(imgView.Pixels, imgView.ImageWidth, imgView.ImageHeight);
            profileView.SetLine(line);

            double[] r = VisionAnalysis.Mtf(line);
            bHaveMtf = r != null;
            for (int i = 0; i < VisionAnalysis.Sections; i++)
            {
                mtf[i] = r != null ? r[i] : 0;
                Label lbl = MtfLabel(i);
                string s = r != null ? r[i].ToString("0.00") : "-";
                if (lbl.Text != s) lbl.Text = s;
            }
        }

        private Label MtfLabel(int i)
        {
            switch (i)
            {
                case 0: return lblMtf1;
                case 1: return lblMtf2;
                case 2: return lblMtf3;
                case 3: return lblMtf4;
                case 4: return lblMtf5;
                default: return lblMtf6;
            }
        }

        // ---------------------------------------------------------------------
        // buttons

        private void btnGrab_Click(object sender, EventArgs e)
        {
            StartAcquisition(0);
        }

        private void btnSnap_Click(object sender, EventArgs e)
        {
            StartAcquisition(1);
        }

        private void btnFreeze_Click(object sender, EventArgs e)
        {
            Freeze();
        }

        private void btnFit_Click(object sender, EventArgs e)
        {
            imgView.FitToWindow();
        }

        // CONNECT takes the camera; DISCONNECT hands it back, closed, so that
        // other software (a GenICam browser, eGrabber Studio) can open it. The
        // camera stays free until CONNECT is pressed again: leaving and coming
        // back to this screen does not take it back.
        private void btnConnect_Click(object sender, EventArgs e)
        {
            if (grabber != null) Disconnect();
            else Connect();
        }

        private void Disconnect()
        {
            if (grabber == null) return;
            CloseCamera();
            bReleased = true;
            strOpenError = "";
            // SEQ no longer waits for VISION before a scan.
            RefreshLink();
            UpdateButtons();
            ShowCamera();
            ShowStatus();
        }

        private void btnBufferApply_Click(object sender, EventArgs e)
        {
            if (grabber == null) return;

            int n;
            if (!int.TryParse(txtBufferCount.Text.Trim(), out n) || n < 2 || n > 256)
            {
                MessageBox.Show(CLanguage.Format("Enter a value from {0} to {1}.", 2, 256), Text,
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtBufferCount.Text = grabber.BufferCount.ToString();
                return;
            }

            // the ring is reallocated with the acquisition stopped, then the
            // GRAB goes on
            bool bWasGrabbing = grabber.IsGrabbing;
            if (bWasGrabbing) Freeze();
            grabber.RestoreBuffer();

            string strError;
            if (!grabber.SetBufferCount(n, out strError))
            {
                MessageBox.Show(CLanguage.Text("The buffers could not be allocated.") + "\n" + strError, Text,
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            txtBufferCount.Text = grabber.BufferCount.ToString();
            ShowCamera();

            if (bWasGrabbing) StartAcquisition(0);
            UpdateButtons();
            ShowStatus();
        }

        // GrabDemo's FILE NEW: an empty view, as before the first frame.
        private void btnNewImage_Click(object sender, EventArgs e)
        {
            if (grabber != null && grabber.IsGrabbing) Freeze();

            int nWas = frame.Length;
            imgView.Clear();
            frame = new byte[0];
            raw = null;
            FreeLargeImage(nWas);
            strLastScanFile = "";
            strImageSource = "";
            lblPixel.Text = "";
            profileView.SetLine(null);
            bHaveMtf = false;
            for (int i = 0; i < VisionAnalysis.Sections; i++)
            {
                mtf[i] = 0;
                MtfLabel(i).Text = "-";
            }
            UpdateButtons();
            ShowStatus();
        }

        private void btnLoadImage_Click(object sender, EventArgs e)
        {
            if (grabber != null && grabber.IsGrabbing) Freeze();

            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = CLanguage.Text("All images") + "|*.bmp;*.png;*.tif;*.tiff;*.jpg|Bitmap (*.bmp)|*.bmp|TIFF (*.tif)|*.tif;*.tiff|*.*|*.*";
                dlg.InitialDirectory = ImageFolder();
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                try
                {
                    int w, h;
                    VisionRaw loaded = IsTiff(dlg.FileName) ? VisionTiff.Load16(dlg.FileName) : null;
                    byte[] data;
                    if (loaded != null)
                    {
                        w = loaded.Width;
                        h = loaded.Height;
                        data = loaded.ToGrey();
                    }
                    else
                    {
                        data = VisionAnalysis.LoadGrey(dlg.FileName, out w, out h);
                    }
                    int nWas = frame.Length;
                    frame = data;
                    raw = loaded;
                    strLastScanFile = "";
                    imgView.Live = false;
                    imgView.SetImage(frame, w, h);
                    FreeLargeImage(nWas);
                    imgView.FitToWindow();
                    strImageSource = Path.GetFileName(dlg.FileName);
                    Analyse();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(CLanguage.Text("The image could not be opened.") + "\n" + ex.Message, Text,
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            UpdateButtons();
            ShowStatus();
        }

        private static bool IsTiff(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".tif" || ext == ".tiff";
        }

        // BMP holds 8 bit only. TIFF holds the camera's own values when they
        // were kept, and is offered first then.
        private void btnSaveImage_Click(object sender, EventArgs e)
        {
            if (!imgView.HasImage) return;
            if (grabber != null && grabber.IsGrabbing) Freeze();

            // A scan image on the screen is offered under the scan's own name in
            // the day's scan folder, where scans used to be saved by themselves.
            bool bScan = strLastScanFile.Length > 0;
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                bool bRaw = raw != null && raw.Width == imgView.ImageWidth && raw.Height == imgView.ImageHeight;
                string ext = bRaw ? ".tif" : ".bmp";
                dlg.Filter = string.Format("Bitmap 8 bit (*.bmp)|*.bmp|TIFF {0} bit (*.tif)|*.tif", bRaw ? raw.Bits : 8);
                dlg.FilterIndex = bRaw ? 2 : 1;
                dlg.DefaultExt = ext.Substring(1);
                if (bScan)
                {
                    string dir = Path.GetDirectoryName(strLastScanFile);
                    try { Directory.CreateDirectory(dir); } catch (Exception) { }
                    dlg.InitialDirectory = dir;
                    dlg.FileName = Path.GetFileNameWithoutExtension(strLastScanFile) + ext;
                }
                else
                {
                    dlg.InitialDirectory = ImageFolder();
                    dlg.FileName = "VISION_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ext;
                }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                // The type was changed in the dialog but the name kept the
                // first type's extension: the type is what was asked for.
                string path = dlg.FileName;
                string extType = dlg.FilterIndex == 2 ? ".tif" : ".bmp";
                if (extType != ext && string.Equals(Path.GetExtension(path), ext, StringComparison.OrdinalIgnoreCase))
                {
                    path = Path.ChangeExtension(path, extType);
                    if (File.Exists(path) &&
                        MessageBox.Show(CLanguage.Format("{0} exists. Replace it?", path), Text,
                                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                }

                try
                {
                    Cursor = Cursors.WaitCursor;
                    if (!IsTiff(path)) imgView.SaveBmp(path);
                    else if (bRaw) VisionTiff.Save16(path, raw);
                    else VisionTiff.Save8(path, imgView.Pixels, imgView.ImageWidth, imgView.ImageHeight);
                    Cursor = Cursors.Default;
                    if (bScan) ScanImageSaved(path);
                }
                catch (Exception ex)
                {
                    Cursor = Cursors.Default;
                    MessageBox.Show(CLanguage.Text("The image could not be saved.") + "\n" + ex.Message, Text,
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void btnProfileSave_Click(object sender, EventArgs e)
        {
            byte[] line = profileView.Line;
            if (line.Length == 0) return;
            if (grabber != null && grabber.IsGrabbing) Freeze();

            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Filter = "Text (*.txt)|*.txt|CSV (*.csv)|*.csv";
                dlg.InitialDirectory = ImageFolder();
                dlg.FileName = "PROFILE_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                try
                {
                    StringBuilder sb = new StringBuilder(line.Length * 5);
                    foreach (byte v in line) sb.Append(v).Append("\r\n");
                    File.WriteAllText(dlg.FileName, sb.ToString());
                }
                catch (Exception ex)
                {
                    MessageBox.Show(CLanguage.Text("The profile could not be saved.") + "\n" + ex.Message, Text,
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        // The six values, tab separated, for a spreadsheet.
        private void lblMtf_Click(object sender, EventArgs e)
        {
            if (!bHaveMtf) return;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < VisionAnalysis.Sections; i++)
            {
                if (i > 0) sb.Append('\t');
                sb.Append(mtf[i].ToString("0.00"));
            }
            sb.Append("\r\n");
            try
            {
                Clipboard.SetText(sb.ToString());
                lblMtfNote.Text = CLanguage.Text("MTF copied to the clipboard.");
            }
            catch (Exception) { }
        }

        private static string ImageFolder()
        {
            string path = Path.Combine(Application.StartupPath, "VisionImage");
            try { Directory.CreateDirectory(path); } catch (Exception) { }
            return path;
        }

        // ---------------------------------------------------------------------
        // display

        private void UpdateButtons()
        {
            bool bOnline = grabber != null;
            bool bGrabbing = bOnline && grabber.IsGrabbing;

            btnGrab.Enabled = bOnline && !bGrabbing;
            btnSnap.Enabled = bOnline && !bGrabbing;
            btnFreeze.Enabled = bGrabbing;
            btnBufferApply.Enabled = bOnline;
            txtBufferCount.ReadOnly = !bOnline;
            // An armed scan is waiting for this camera, so it is not handed
            // back in the middle of one.
            btnConnect.Text = CLanguage.Text(bOnline ? "DISCONNECT" : "CONNECT");
            btnConnect.Role = bOnline ? HmiButtonRole.Primary : HmiButtonRole.Normal;
            btnConnect.Enabled = !bGrabbing && !bScanArmed;
            btnScanLink.Enabled = !bScanArmed;
            btnScanTrigger.Enabled = !bScanArmed;
            btnWiringA.Enabled = !bScanArmed;
            btnWiringB.Enabled = !bScanArmed;
            btnLoadImage.Enabled = !bScanArmed;
            btnSaveImage.Enabled = imgView.HasImage;
            btnNewImage.Enabled = imgView.HasImage;
            btnFit.Enabled = imgView.HasImage;
        }

        private void ShowCamera()
        {
            if (grabber == null)
            {
                lblCamera.Text = "-";
                return;
            }
            string name = grabber.DeviceName.Length > 0 ? grabber.DeviceName + "   " : "";
            lblCamera.Text = name + CLanguage.Format("{0} x {1}  {2}", grabber.CameraWidth, grabber.CameraHeight, grabber.PixelFormat)
                           + "\n" + CLanguage.Format("Buffers: {0}", grabber.BufferCount);
        }

        private void ShowStatus()
        {
            StringBuilder sb = new StringBuilder();
            string link = LinkStatusLine();
            if (grabber == null)
            {
                sb.Append(CLanguage.Text(bReleased
                    ? "Disconnected. The camera is free for other software (GenICam). CONNECT takes it back."
                    : "Offline. BMP files can be opened."));
                if (link.Length > 0) sb.Append("\n").Append(link);
                if (strScanStartResult.Length > 0) sb.Append("\n").Append(strScanStartResult);
                if (strOpenError.Length > 0) sb.Append("\n").Append(strOpenError);
                lblVisionStatus.ForeColor = bTriedOpen ? HmiTheme.Warning : HmiTheme.TextMuted;
                lblVisionStatus.Text = sb.ToString();
                return;
            }

            bool bGrabbing = grabber.IsGrabbing;
            sb.Append(bScanArmed ? CLanguage.Text("Waiting for the scan") : bGrabbing ? CLanguage.Text("Grabbing") : CLanguage.Text("Stopped"));
            if (strImageSource.Length > 0) sb.Append("   ").Append(CLanguage.Format("Image: {0}", strImageSource));
            sb.Append("\n").Append(CLanguage.Format("Received {0}   Displayed {1}   Rejected {2}",
                                                    grabber.FramesReceived, grabber.FramesDisplayed, grabber.FramesRejected));
            string fmt = grabber.LastFormat;
            if (fmt.Length > 0) sb.Append("\n").Append(CLanguage.Format("Last frame: {0}", fmt));

            bool bWarn = false;
            if (grabber.IsInternalScan) sb.Append("\n").Append(CLanguage.Text("Scan: camera internal trigger, start on the first pulse"));
            else if (grabber.IsLiveMode) sb.Append("\n").Append(CLanguage.Format("Live: {0}", CSystemConfig.VisionLiveCameraFeatures));
            if (strLiveError.Length > 0) { sb.Append("\n").Append(strLiveError); bWarn = true; }
            if (link.Length > 0) sb.Append("\n").Append(link);
            if (strLinkError.Length > 0) { sb.Append("\n").Append(strLinkError); bWarn = true; }
            if (strScanResult.Length > 0) { sb.Append("\n").Append(strScanResult); bWarn |= bScanWarn; }
            if (strScanStartResult.Length > 0) { sb.Append("\n").Append(strScanStartResult); bWarn |= bScanStartWarn; }
            string err = grabber.LastError;
            if (err.Length > 0)
            {
                sb.Append("\n").Append(err);
                bWarn = true;
            }
            if (bGrabbing && bWaitingFirstFrame && grabber.FramesReceived == 0 &&
                unchecked(Environment.TickCount - nTickStart) > NoFrameWarnMs)
            {
                sb.Append("\n").Append(CLanguage.Text("No frame yet. Check the camera trigger and the CoaXPress link."));
                bWarn = true;
            }

            lblVisionStatus.ForeColor = bWarn ? HmiTheme.Warning : (bGrabbing ? HmiTheme.Normal : HmiTheme.TextMuted);
            lblVisionStatus.Text = sb.ToString();
        }

        private void tmrStatus_Tick(object sender, EventArgs e)
        {
            CheckScanTimeout();
            ShowStatus();
        }

        private string LinkStatusLine()
        {
            if (!ScanLinkOn) return "";
            string wiring = CSystemConfig.VisionWiring == "A"
                          ? CLanguage.Text("wiring A (through the grabber)")
                          : CLanguage.Text("wiring B (camera direct)");
            string seq = grabber == null ? CLanguage.Text("does not wait (VISION offline)")
                       : bSeqTookLink ? CLanguage.Text("waits for VISION") : CLanguage.Text("not answering");
            return CLanguage.Format("Scan link on, {0}, SEQ {1}", wiring, seq);
        }

        private void ImgView_PixelChanged(object sender, VisionPixelEventArgs e)
        {
            string size = imgView.HasImage ? CLanguage.Format("{0} x {1}", imgView.ImageWidth, imgView.ImageHeight) : "";
            string zoom = imgView.HasImage ? string.Format("   {0:0.##} %", imgView.Zoom * 100) : "";
            if (e.Value < 0)
                lblPixel.Text = size + zoom;
            else
                lblPixel.Text = size + zoom + "   " + CLanguage.Format("X {0}  Y {1}  value {2}", e.X, e.Y, e.Value);
        }
    }
}
