using System;
using System.IO;
using System.Windows.Forms;

namespace MMI
{
    // What the top bar shows for VISION.
    public enum eVisionLink
    {
        NotOpened,      // grey  "VISION: -"
        Offline,        // red   "VISION: Disconnected"
        Connected,      // grey  "VISION: Connected", scan link off or not taken by SEQ
        Ready,          // green "VISION: Connected", SEQ waits for VISION before each scan
    }

    // The scan link: the line scan camera takes the lines of a TRIGGER scan.
    //
    //   SCAN LINK on    the grabber gets the wiring's features (A: the trigger
    //                   comes into a Coaxlink input, B: straight into the
    //                   camera) and SEQ is told to wait for VISION before
    //                   every scan (the handshake, _scantriggervision).
    //   TRIGGER START   PrepareForScan: one buffer = the scan's line count,
    //                   one frame armed, then READY to SEQ. SEQ goes to the
    //                   start position, waits for that ready (WAIT VISION) and
    //                   only then arms the trigger, so no line is lost.
    //   the scan        every trigger pulse is one line; the full buffer is
    //                   the image. It is shown and analysed; SAVE IMAGE saves it.
    //   DONE / ABORTED  ScanFinished compares SEQ's trigger count, the lines
    //                   expected and the lines received.
    //
    // The camera itself is not written: its trigger setting matches the wiring
    // and is set up beforehand.
    public partial class FormVision
    {
        // A scan image bigger than this is refused: it would not fit the
        // display (GDI+) or memory. Shorter scans or a coarser pitch fit.
        private const long MaxScanBytes = 512L * 1024 * 1024;
        // After SEQ's DONE, how long the last lines may take to arrive.
        private const int ScanFrameWaitMs = 2000;
        // How often SEQ is reminded of the link (it forgets on a restart).
        private const int LinkRefreshMs = 2000;

        private eVisionLink linkState = eVisionLink.NotOpened;
        private bool bSeqTookLink;
        private bool bWiringApplied;
        private string strLinkError = "";

        // A scan the operator ran with VISION offline (TRIGGER asked); only
        // for the status line.
        private bool bOfflineScan;

        // The recipe said VISION SKIP, so this run is the stage alone.
        // Nothing was armed, so the end of it has nothing to report but
        // whether the stage finished its round trips.
        private bool bMotorOnlyScan;
        // SEQ has been told not to wait (it may still hold a use from before
        // an MMI restart, or from before VISION went offline).
        private bool bSeqUseOffSent;

        private bool bScanArmed;
        private bool bScanGotFrame;
        private bool bScanSeqDone;
        private int nScanLines;
        private int nScanTriggers = -1;
        private int nScanReceivedLines;
        // Lead-in lines to cut off the top of this scan, and how many were.
        private int nScanSkipLines;
        private int nScanCutLines;
        // The grabber's event counters when this scan was armed.
        private System.Collections.Generic.Dictionary<string, long> scanCountersBefore;

        // What the grabber counted during this scan - pulses at its input,
        // triggers sent to the camera, scans started - as one status line.
        // Read after the acquisition has stopped. A scan with no image shows
        // whether the pulses arrived and whether anything reached the camera.
        private string ScanCounterNote()
        {
            if (grabber == null || scanCountersBefore == null) return "";
            string s = VisionGrabber.EventCounterChanges(scanCountersBefore, grabber.ReadEventCounters());
            scanCountersBefore = null;
            // in the log too: the status line is gone with the next scan
            CThreadMMILog.GetInstance.AddMMILog("[VISION] scan " + (CSystemConfig.VisionInternalTrigger ? "internal" : "external")
                           + ", wiring " + CSystemConfig.VisionWiring + ", grabber events: " + (s.Length > 0 ? s : "-"));
            return s.Length > 0 ? "\n" + CLanguage.Format("Grabber events: {0}", s) : "";
        }
        // The camera's angle to the motion, from the scan just taken (see
        // VisionRotation), as one status line and one log line. It is what
        // the camera is turned by until the TDI blur goes: the target need not
        // be lined up. A scan with no clean straight edges says so instead.
        private string RotationNote()
        {
            if (!imgView.HasImage) return "";
            VisionRotation.Result r;
            try
            {
                r = VisionRotation.Measure(imgView.Pixels, imgView.ImageWidth, imgView.ImageHeight);
            }
            catch (Exception ex)
            {
                CThreadMMILog.GetInstance.AddMMILog("[VISION] rotation not measured: " + ex.Message);
                return "";
            }

            if (!r.Ok)
            {
                CThreadMMILog.GetInstance.AddMMILog(string.Format("[VISION] rotation not measured, edges vertical {0} horizontal {1}",
                                                                  r.VerticalEdges, r.HorizontalEdges));
                return "\n" + CLanguage.Text("Rotation: not measured (no straight edges)");
            }

            CThreadMMILog.GetInstance.AddMMILog(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "[VISION] rotation: sensor vs motion {0:+0.000;-0.000} deg (+/-{1:0.000}), target vs motion {2:+0.000;-0.000} deg, edges vertical {3} horizontal {4}",
                r.SensorVsMotionDeg, r.SpreadDeg, r.TargetVsMotionDeg, r.VerticalEdges, r.HorizontalEdges));
            return "\n" + CLanguage.Format("Rotation: sensor vs motion {0:+0.00;-0.00}° (±{1:0.00}°), target vs motion {2:+0.00;-0.00}°",
                                           r.SensorVsMotionDeg, r.SpreadDeg, r.TargetVsMotionDeg);
        }

        // Where across the sensor the scan is sharp (see VisionFocus), as one
        // short status line and one log line with the widths per 1024 columns.
        // Levelled when the column in focus is near the middle (8,192) and it
        // stays there from the scan's start to its end.
        private string FocusNote()
        {
            if (!imgView.HasImage) return "";
            VisionFocus.Result r;
            try
            {
                r = VisionFocus.Measure(imgView.Pixels, imgView.ImageWidth, imgView.ImageHeight);
            }
            catch (Exception ex)
            {
                CThreadMMILog.GetInstance.AddMMILog("[VISION] focus not measured: " + ex.Message);
                return "";
            }

            if (!r.Ok)
            {
                CThreadMMILog.GetInstance.AddMMILog(string.Format("[VISION] focus not measured, edges {0} cells {1}, width per 1024 px: {2}",
                                                                  r.Edges, r.Cells, r.Profile));
                return "\n" + CLanguage.Text("Focus: not measured (too few sharp edges)");
            }

            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            CThreadMMILog.GetInstance.AddMMILog(string.Format(inv,
                "[VISION] focus: best x {0} (scan start {1}, end {2}), edge width left {3:0.0} centre {4:0.0} right {5:0.0} px, min {6:0.0}, "
              + "tilt {7:+0.0;-0.0} bow {8:+0.0;-0.0} along scan {9:+0.0;-0.0} px (rms {10:0.00}), edges {11} cells {12}, width per 1024 px: {13}",
                FocusX(r.BestX), FocusX(r.BestXStart), FocusX(r.BestXEnd), r.WidthLeft, r.WidthCentre, r.WidthRight, r.MinWidth,
                r.Tilt, r.Bow, r.ScanTilt, r.Rms, r.Edges, r.Cells, r.Profile));
            return "\n" + CLanguage.Format("Focus: best X {0} ({1}→{2}), width L/C/R {3:0}/{4:0}/{5:0} px",
                                           FocusX(r.BestX), FocusX(r.BestXStart), FocusX(r.BestXEnd), r.WidthLeft, r.WidthCentre, r.WidthRight);
        }

        // A column for the focus line; "-" when focus is outside the image.
        private static string FocusX(double x)
        {
            return double.IsNaN(x) ? "-" : x.ToString("N0");
        }

        private int nScanFinishTick;
        private string strScanResult = "";
        private bool bScanWarn;
        // The name SAVE IMAGE offers for the scan image on the screen; empty once
        // another image replaces it.
        private string strLastScanFile = "";
        private const string ScanNotSavedText = "Not saved. SAVE IMAGE saves the image.";

        // SAVE IMAGE wrote the scan image: the status line says where.
        private void ScanImageSaved(string path)
        {
            string note = CLanguage.Text(ScanNotSavedText);
            string saved = CLanguage.Format("Saved: {0}", path);
            strScanResult = strScanResult.Contains(note) ? strScanResult.Replace(note, saved) : strScanResult + "\n" + saved;
            CThreadMMILog.GetInstance.AddMMILog("[VISION] scan image saved: " + path);
            ShowStatus();
        }

        private Timer tmrLink;

        private void InitScanLink()
        {
            btnScanLink.Checked = CSystemConfig.VisionScanLink;
            ShowWiring();

            tmrLink = new Timer { Interval = LinkRefreshMs };
            tmrLink.Tick += (s, e) => { RefreshLink(); CheckScanTimeout(); };
            tmrLink.Start();
        }

        public eVisionLink LinkState { get { return linkState; } }

        private bool ScanLinkOn { get { return CSystemConfig.VisionScanLink; } }

        // Opens the grabber at program start, so the top bar says where VISION
        // stands without the screen having been visited.
        public void ConnectAtStartup()
        {
            if (!bTriedOpen) Connect();
        }

        // ---------------------------------------------------------------------
        // link

        // The wiring's features on the grabber, and the handshake on in SEQ;
        // or both back off. Called when the link or the wiring changes, after a
        // connect, and every LinkRefreshMs.
        //
        // SEQ waits for VISION only while the grabber is open. With VISION
        // offline it is told not to wait, so a scan the operator chooses to
        // run anyway (TRIGGER asks first) goes like one with the link off,
        // with no extra round trip at START.
        private void RefreshLink()
        {
            if (ScanLinkOn && grabber != null)
            {
                bSeqUseOffSent = false;
                if (grabber != null && !bWiringApplied && !grabber.IsGrabbing)
                {
                    string strError;
                    string features = CSystemConfig.VisionWiring == "A" ? CSystemConfig.VisionFeaturesA : CSystemConfig.VisionFeaturesB;
                    grabber.RestoreDeviceFeatures();
                    bWiringApplied = grabber.SetDeviceFeatures(CSystemConfig.ParseFeatures(features), out strError);
                    strLinkError = bWiringApplied ? "" : CLanguage.Format("Grabber setting for wiring {0} refused: {1}", CSystemConfig.VisionWiring, strError);
                }
                bSeqTookLink = SendLink(true, -1, 0);
            }
            else
            {
                if (bSeqTookLink || !bSeqUseOffSent) bSeqUseOffSent = SendLink(false, 0, 0);
                bSeqTookLink = false;
                if (grabber != null && !grabber.IsGrabbing)
                {
                    if (bWiringApplied) grabber.RestoreDeviceFeatures();
                    grabber.RestoreBuffer();
                }
                bWiringApplied = false;
                if (!ScanLinkOn) strLinkError = "";
            }
            ShowLinkState();
        }

        // The handshake to SEQ; true when SEQ answers holding what was sent.
        private bool SendLink(bool bUse, int nReady, int nLines)
        {
            // a send to a SEQ that is not there blocks for its timeout; the
            // refresh brings the link back once SEQ answers again
            if (MmiGV.pShMem == null || (frmMain != null && !frmMain.IsSeqLinked)) return false;
            int nTries = nReady < 0 ? 1 : 3;
            for (int k = 0; k < nTries; k++)
            {
                try
                {
                    if (MmiGV.pShMem.SetScanTriggerVision(bUse, nReady, nLines) &&
                        MmiGV.pShMem.bScanTriggerVisionUse == bUse &&
                        (nReady < 0 || MmiGV.pShMem.bScanTriggerVisionReady == (nReady == 1)))
                        return true;
                }
                catch (Exception) { return false; }
            }
            return false;
        }

        private void ShowLinkState()
        {
            eVisionLink s;
            if (grabber == null) s = bTriedOpen ? eVisionLink.Offline : eVisionLink.NotOpened;
            else s = (ScanLinkOn && bSeqTookLink && bWiringApplied) ? eVisionLink.Ready : eVisionLink.Connected;

            linkState = s;
            if (frmMain != null) frmMain.ShowVisionLink(s);
        }

        private void btnScanLink_Click(object sender, EventArgs e)
        {
            if (grabber != null && grabber.IsGrabbing) Freeze();

            CSystemConfig.VisionScanLink = !CSystemConfig.VisionScanLink;
            btnScanLink.Checked = CSystemConfig.VisionScanLink;
            CSystemConfig.SaveVision();
            bWiringApplied = false;
            RefreshLink();
            UpdateButtons();
            ShowStatus();
        }

        private void btnWiringA_Click(object sender, EventArgs e) { SetWiring("A"); }
        private void btnWiringB_Click(object sender, EventArgs e) { SetWiring("B"); }

        private void SetWiring(string w)
        {
            if (CSystemConfig.VisionWiring != w)
            {
                if (grabber != null && grabber.IsGrabbing) Freeze();
                CSystemConfig.VisionWiring = w;
                CSystemConfig.SaveVision();
                bWiringApplied = false;
                RefreshLink();
            }
            ShowWiring();
            ShowStatus();
        }

        private void ShowWiring()
        {
            btnWiringA.Checked = CSystemConfig.VisionWiring == "A";
            btnWiringB.Checked = CSystemConfig.VisionWiring == "B";
        }

        // ---------------------------------------------------------------------
        // scan

        // TRIGGER START, before the START goes to SEQ. True when the scan may
        // go ahead: the link is off, or VISION is armed and SEQ holds the ready.
        //
        // nSkipLines: the lines the lead-in adds to the top, cut off the image
        // before it is shown and saved (see CSystemConfig.VisionScanLeadInMm).
        //
        // dLineRateHz: SEQ's line rate for the recipe, which the camera runs
        // at by itself when [VISION] INTERNAL TRIGGER is on.
        public bool PrepareForScan(int nLines, int nSkipLines, double dLineRateHz, out string strError)
        {
            strError = "";
            strLastScanFile = "";
            DropRaw();
            nScanSkipLines = (nSkipLines > 0 && nSkipLines < nLines) ? nSkipLines : 0;
            if (!ScanLinkOn) return true;

            if (grabber == null)
            {
                strError = CLanguage.Text("VISION is offline. Connect it, or turn SCAN LINK off.");
                return false;
            }
            if (nLines <= 0)
            {
                strError = CLanguage.Text("The scan has no lines. SET the recipe first.");
                return false;
            }
            long nBytes = (long)Math.Max(1, grabber.CameraWidth) * nLines;
            if (nBytes > MaxScanBytes)
            {
                strError = CLanguage.Format("The scan image would be {0:N0} MB, more than {1:N0} MB. Shorten the scan or use a coarser pitch.",
                                            nBytes / (1024 * 1024), MaxScanBytes / (1024 * 1024));
                return false;
            }

            if (grabber.IsGrabbing) grabber.Stop();
            // A live GRAB put the camera in free run. Its end event reaches the
            // screen only later, through the message queue, so the camera goes
            // back on its trigger here, before the scan is armed.
            grabber.RestoreLiveFeatures();
            if (!bWiringApplied) RefreshLink();
            if (!bWiringApplied)
            {
                strError = strLinkError;
                return false;
            }

            string strBuf;
            if (!grabber.SetScanBuffer(nLines, out strBuf))
            {
                strError = CLanguage.Text("The scan could not be set up.") + "\n" + strBuf;
                return false;
            }

            // Camera internal trigger: the camera on its own line rate, the
            // grabber starting the scan on the first pulse of the block at
            // its input. Set after the scan buffer (which starts the setup
            // note afresh) and put back when this scan's acquisition ends.
            if (CSystemConfig.VisionInternalTrigger)
            {
                string strInt;
                if (!grabber.SetScanInternalTrigger(CSystemConfig.ParseFeatures(CSystemConfig.VisionInternalCameraFeatures),
                                                    CSystemConfig.VisionInternalLineRateFeature, dLineRateHz,
                                                    CSystemConfig.ParseFeatures(CSystemConfig.VisionInternalGrabberFeatures),
                                                    out strInt))
                {
                    grabber.RestoreBuffer();
                    strError = CLanguage.Text("The camera internal trigger could not be set up.") + "\n" + strInt;
                    return false;
                }
            }

            // The grabber's event counters as the scan is armed, to tell
            // afterwards how far the lines got (see ScanCounterNote).
            scanCountersBefore = grabber.ReadEventCounters();

            if (!grabber.Start(1))
            {
                grabber.RestoreLiveFeatures();
                strError = CLanguage.Text("The grabber could not be started.");
                return false;
            }
            if (!SendLink(true, 1, nLines))
            {
                grabber.Stop();
                strError = CLanguage.Text("SEQ did not take the VISION ready.");
                return false;
            }

            bSeqTookLink = true;
            bMotorOnlyScan = false;
            bScanArmed = true;
            bScanGotFrame = false;
            bScanSeqDone = false;
            nScanLines = nLines;
            nScanTriggers = -1;
            nScanReceivedLines = 0;
            bScanWarn = false;
            strScanResult = CLanguage.Format("Scan: waiting for {0:N0} lines", nLines);

            // What the camera did with the frame length. A scan that comes back
            // short is only diagnosable if this is on the screen next to it.
            if (grabber.ScanSetupNote.Length > 0)
                strScanResult += " (" + grabber.ScanSetupNote + ")";
            nTickStart = Environment.TickCount;
            bWaitingFirstFrame = false;     // a scan's first lines come after the move
            imgView.Live = true;
            UpdateButtons();
            ShowStatus();
            ShowLinkState();
            return true;
        }

        // TRIGGER asks before a START: the link is on but VISION cannot take
        // the lines.
        public bool LinkOnButOffline { get { return ScanLinkOn && grabber == null; } }

        // TRIGGER, the operator chose to scan anyway (an oscilloscope check of
        // the trigger with no camera). SEQ already does not wait while VISION
        // is offline; this only says so on the status.
        public void ScanWithoutVision()
        {
            bOfflineScan = true;
            strScanResult = CLanguage.Text("Scan: run without VISION (this scan only)");
            bScanWarn = true;
            ShowStatus();
        }

        // TRIGGER: the START was not sent, or SEQ refused it.
        public void CancelScan()
        {
            bOfflineScan   = false;
            bMotorOnlyScan = false;
            if (!bScanArmed) return;
            bScanArmed = false;
            if (grabber != null) grabber.Stop();
            SendLink(true, 0, 0);
            strScanResult = CLanguage.Text("Scan: not started");
            bScanWarn = true;
            UpdateButtons();
            ShowStatus();
        }

        // TRIGGER, the recipe says VISION SKIP. The stage runs on its own:
        // the grabber is not armed and SEQ is not told to wait for it, so this
        // only says on the status what the run is.
        public void ScanMotorOnly()
        {
            bOfflineScan   = false;
            bMotorOnlyScan = true;
            bScanArmed     = false;
            bScanGotFrame  = false;
            strScanResult  = CLanguage.Text("Scan: motor only (VISION SKIP)");
            bScanWarn      = false;
            UpdateButtons();
            ShowStatus();
        }

        // TRIGGER, from SEQ's event: the cycle ended (7 DONE, 8 ABORTED).
        public void ScanFinished(int nState, int nTriggerCount)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => ScanFinished(nState, nTriggerCount))); return; }
            if (bMotorOnlyScan)
            {
                strScanResult = CLanguage.Format("Scan: motor only, {0}",
                                                 nState == 7 ? "DONE" : "ABORTED");
                bMotorOnlyScan = false;
                bScanWarn = (nState != 7);
                ShowStatus();
                return;
            }
            if (bOfflineScan)
            {
                strScanResult = CLanguage.Format("Scan without VISION: {0}, triggers {1}",
                                                 nState == 7 ? "DONE" : "ABORTED", nTriggerCount < 0 ? "-" : nTriggerCount.ToString("N0"));
                bOfflineScan = false;
                ShowStatus();
                return;
            }
            if (!bScanArmed && !bScanGotFrame) return;

            nScanTriggers = nTriggerCount;
            if (nState != 7)
            {
                bScanArmed = false;
                if (grabber != null && grabber.IsGrabbing) grabber.Stop();
                strScanResult = CLanguage.Text("Scan: aborted by SEQ") + ScanCounterNote();
                bScanWarn = true;
                ShowStatus();
                UpdateButtons();
                return;
            }

            bScanSeqDone = true;
            nScanFinishTick = Environment.TickCount;
            if (bScanGotFrame) ReportScan();
            // else the lines may still be on their way; CheckScanTimeout waits
        }

        // The frame of an armed scan arrived (AcquisitionEnded).
        private void ScanFrameArrived()
        {
            bScanArmed = false;
            bScanGotFrame = true;
            nScanReceivedLines = imgView.ImageHeight;

            // The lead-in's lines off the top: what the TDI stages gathered
            // while the stage stood still, not the object. Only from a scan
            // that came back whole, so the cut lines are the lead-in's.
            nScanCutLines = 0;
            if (nScanSkipLines > 0 && nScanReceivedLines == nScanLines && imgView.Pixels != null)
            {
                int w = imgView.ImageWidth, h = imgView.ImageHeight;
                byte[] px = imgView.Pixels;
                Buffer.BlockCopy(px, nScanSkipLines * w, px, 0, (h - nScanSkipLines) * w);
                if (raw != null && raw.Width == w && raw.Height == h) raw.CutTop(nScanSkipLines);
                imgView.SetImage(px, w, h - nScanSkipLines);
                imgView.Invalidate();
                Analyse();
                nScanCutLines = nScanSkipLines;
            }

            // Not saved here: a scan image is written only when SAVE IMAGE is
            // pressed. This is the name SAVE IMAGE offers for it - the day's scan
            // folder, the recipe and the time the scan came in.
            string recipe = "";
            try { recipe = CRecipeCtl.CurMaterialRcp.Material_NAME ?? ""; } catch (Exception) { }
            foreach (char c in Path.GetInvalidFileNameChars()) recipe = recipe.Replace(c, '_');
            strLastScanFile = Path.Combine(ImageFolder(), "Scan", DateTime.Now.ToString("yyyyMMdd"),
                                           "SCAN_" + (recipe.Length > 0 ? recipe + "_" : "") + DateTime.Now.ToString("HHmmss") + ".bmp");

            if (bScanSeqDone) ReportScan();
            else strScanResult = CLanguage.Format("Scan: {0:N0} lines received", nScanReceivedLines);
        }

        private void ReportScan()
        {
            bool bLinesOk = nScanReceivedLines == nScanLines;
            bool bTrigOk = nScanTriggers < 0 || nScanTriggers == nScanLines;
            bScanWarn = !bLinesOk || !bTrigOk;
            strScanResult = CLanguage.Format("Scan: lines {0:N0} / expected {1:N0}, triggers {2}",
                                             nScanReceivedLines, nScanLines, nScanTriggers < 0 ? "-" : nScanTriggers.ToString("N0"))
                          + (bScanWarn ? "  " + CLanguage.Text("MISMATCH") : "  OK");

            // Most wanted first: the status block is a fixed height and the
            // end of a long note is cut off. The rotation, the focus and where
            // the image went come straight after the verdict; the grabber's event counts,
            // the longest and also in the log, go last.
            strScanResult += RotationNote();
            strScanResult += FocusNote();

            // The image is on the screen only; SAVE IMAGE keeps it, and this line
            // then says where it went (see ScanImageSaved).
            if (strLastScanFile.Length > 0)
            {
                strScanResult += "\n" + CLanguage.Text(ScanNotSavedText);
            }
            if (nScanCutLines > 0)
                strScanResult += "\n" + CLanguage.Format("Lead-in: {0:N0} lines cut, image {1:N0} lines", nScanCutLines, nScanReceivedLines - nScanCutLines);
            strScanResult += ScanCounterNote();

            bScanSeqDone = false;
            bScanGotFrame = false;
            ShowStatus();
        }

        // Called with the status refresh: SEQ is done but the buffer never
        // filled, which means fewer lines came than the buffer holds.
        private void CheckScanTimeout()
        {
            if (!bScanSeqDone || bScanGotFrame) return;
            if (unchecked(Environment.TickCount - nScanFinishTick) < ScanFrameWaitMs) return;

            bScanSeqDone = false;
            bScanArmed = false;
            if (grabber != null && grabber.IsGrabbing) grabber.Stop();
            strScanResult = CLanguage.Format("Scan: no image. Fewer lines than {0:N0} arrived (triggers {1}). Check the trigger wiring and the camera trigger setting.",
                                             nScanLines, nScanTriggers < 0 ? "-" : nScanTriggers.ToString("N0"))
                          + ScanCounterNote();
            bScanWarn = true;
            UpdateButtons();
            ShowStatus();
        }
    }
}
