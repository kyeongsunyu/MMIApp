using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace MMI
{
    // The scan recipe panel of the TRIGGER screen: the four positions, pixel
    // resolution, speed and pulse width, with SET, START, STOP and OUTPUT TEST.
    // It moved here from the Production screen as it was, so it sits beside
    // the counter board, the geometry and the motor it drives.
    //
    // CThreadMain reads the scan display for this screen; RenderFromSeq hands
    // it to RenderScanTriggerDisplay while bScanTriggerWatch is set, as the
    // Production screen's own poll used to.
    public partial class FormScanTrigger
    {
        #region SCAN TRIGGER

        // The panel takes the four recipe numbers and hands them to SEQ, which
        // owns every derived value. Nothing here recomputes a speed or a line
        // count: SEQ works them out from the recipe and reports them back, and a
        // second answer computed here could only disagree with the one the
        // machine actually runs.
        //
        // The five inputs are typed straight into their text boxes. Editing any
        // of them drops the computed rows, which are stale the moment an input
        // moves, and takes START away again until the recipe is re-sent.
        //
        // Speed is entered and the line rate is computed, not the other way
        // round: speed is what the machine is commanded to do and what the tact
        // time is argued about in, while the line rate is what falls out of it
        // and the pitch. The camera is then set from a number nobody had to
        // work out by hand.

        // The axis the trigger runs on. Single scan axis for now; when a second
        // one appears this becomes a selection rather than a constant.
        private const uint ScanTriggerAxis = 0;

        // Mirrors SCANTRIGGER_PULSE_MAX_DUTY and SCANTRIGGER_PULSE_MIN_US in
        // SEQ04_ScanTrigger.cpp. SEQ owns the decision; this side only explains
        // it, so if the two ever drift the result is a wrong explanation rather
        // than a wrong refusal.
        private const double ScanTriggerPulseMaxDuty = 0.4;
        private const double ScanTriggerPulseMinUs   = 1.0;

        // SCANTRIGGER_MODE in SharedMemBase.h.
        //
        // PERIODIC is the encoder comparator: one pulse every N counts, and N
        // is a whole number, so with a 1 um encoder the pixel resolution can
        // only be a whole number of micrometres. 18.1 um is refused, not
        // rounded, because rounding it costs 100 nm on every line in the same
        // direction and comes out of the image as a 0.55 % stretch.
        //
        // TIMER is a free running oscillator. The rate is a whole number of Hz
        // and nothing else is quantised, so SEQ rounds the rate and trims the
        // speed to match - which makes any pixel resolution exact, to the
        // nanometre and below. What it gives up is the encoder: the pitch is
        // then only as good as the stage's velocity is steady, and the ends of
        // the scan are found by software rather than by the comparator.
        private const uint ScanTriggerModePeriodic = 0;
        private const uint ScanTriggerModeTimer    = 1;

        private uint ScanTriggerMode()
        {
            return rdoScanTrigTimer.Checked ? ScanTriggerModeTimer : ScanTriggerModePeriodic;
        }

        // Same as any other input: the recipe on screen no longer matches what
        // SEQ was told, so SET has to be pressed again before START means
        // anything.
        private void ScanTriggerMode_CheckedChanged(object sender, EventArgs e)
        {
            ScanTriggerInput_TextChanged(sender, e);
        }

        // VISION USE / SKIP.
        //
        // USE  : the grabber is armed before the move and SEQ waits at the start
        //        position until VISION says it is ready, so no lines are lost.
        // SKIP : the stage runs on its own. VISION is not armed and SEQ does not
        //        wait for it, which is how the motion is checked by itself.
        //        The trigger output still runs, so a scope still sees it.
        private const uint ScanTriggerVisionUse  = 0;
        private const uint ScanTriggerVisionSkip = 1;

        private uint ScanTriggerVisionMode()
        {
            return rdoScanTrigVisionSkip.Checked ? ScanTriggerVisionSkip
                                                 : ScanTriggerVisionUse;
        }

        private bool ScanTriggerVisionIsSkip()
        {
            return ScanTriggerVisionMode() == ScanTriggerVisionSkip;
        }

        // Camera internal trigger (method A), [VISION] INTERNAL TRIGGER.
        // VISION's alone: SEQ runs the same motion and the same pulses either
        // way, so the recipe SEQ holds stays good and no SET is needed. It
        // needs the pulses on the Coaxlink input as well (wiring A).
        private void chkScanTrigCamInternal_CheckedChanged(object sender, EventArgs e)
        {
            if (CSystemConfig.VisionInternalTrigger == chkScanTrigCamInternal.Checked) return;
            CSystemConfig.VisionInternalTrigger = chkScanTrigCamInternal.Checked;
            CSystemConfig.SaveInternalTrigger();
        }

        private void ScanTriggerVisionMode_CheckedChanged(object sender, EventArgs e)
        {
            ScanTriggerInput_TextChanged(sender, e);
        }

        // How many round trips the stage runs. One round trip is forward
        // through the trigger block and back to the start position.
        private const uint ScanTriggerCyclesMin = 1;
        private const uint ScanTriggerCyclesMax = 999;

        // The scan geometry lives in the motor index table: 50 and above are
        // MOTOR_COMMON rows, so they belong to the machine rather than to one
        // device, and the motor screen names and edits the same four. SET writes
        // all four positions and the scan speed into them, so the panel and the
        // motor screen are two views of one table rather than two tables.
        //
        //   50 SCAN START / 51 SCAN TRIGGER START / 52 SCAN TRIGGER END / 53 SCAN END
        private const int ScanTriggerIdxFirst = 50;
        private const int ScanTriggerIdxLast  = 53;
        private const int ScanTriggerIdxCount = ScanTriggerIdxLast - ScanTriggerIdxFirst + 1;

        // Set while a recipe has been accepted or a cycle is running. Read by
        // CThreadMain, which does the polling: every other shared memory read in
        // this program goes through that thread, and MemPort takes a mutex the
        // thread holds almost continuously, so a UI timer asking for the same
        // mutex loses the race most of the time and reports a link that is fine
        // as broken.
        public volatile bool bScanTriggerWatch = false;

        // MainRecipeLoad runs on the recipe loading thread and CThreadMain runs on
        // its own, but WinForms only lets the thread that created a control touch
        // it. Guard the entry points rather than trusting every caller to marshal:
        // one that forgot took the program down during start-up, on the first
        // label this panel writes.
        //
        // Before the handle exists there is no cross-thread rule to break and
        // BeginInvoke would throw, so in that case the caller carries on and
        // writes the controls directly.
        private bool ScanTriggerToUiThread(MethodInvoker work)
        {
            if (IsHandleCreated && InvokeRequired)
            {
                BeginInvoke(work);
                return true;
            }
            return false;
        }

        // Called once the recipe is in memory - at start from MainRecipeLoad, and
        // again whenever the device changes. Fills the panel only; it does not
        // send anything to SEQ. SET stays a deliberate act, so the operator sees
        // the verdict against the machine as it is right now rather than having
        // a recipe pushed in behind them at start-up.
        private const string RecipeNumberFormat = "0.00##########";

        public void LoadScanTriggerFromRecipe()
        {
            if (ScanTriggerToUiThread(LoadScanTriggerFromRecipe)) return;

            CRcpMaterial rcp = CRecipeCtl.CurMaterialRcp;
            if (rcp == null) return;

            // The values as last SET, not rounded: a 0.689 um pitch shown as
            // 0.69 would be sent back as 0.69 by the next SET. At least two
            // decimals, as the boxes have always shown.
            txtScanTrigPitch.Text = rcp.ScanPixelRes.ToString(RecipeNumberFormat);
            txtScanTrigSpeed.Text = rcp.ScanSpeed.ToString(RecipeNumberFormat);
            txtScanTrigPulse.Text = rcp.ScanPulseWidth.ToString(RecipeNumberFormat);
            txtScanTrigLeadIn.Text = CSystemConfig.VisionScanLeadInMm.ToString("0.000");
            chkScanTrigCamInternal.Checked = CSystemConfig.VisionInternalTrigger;

            LoadScanPositionsFromMotorTable();

            // Setting the text fires TextChanged, which does this too. Doing it
            // here as well keeps the state right without depending on that.
            bScanTriggerWatch = false;
            InvalidateScanRecipe();
            ClearScanTriggerDisplay();
            lblScanTrigResult.Text = "-";
        }

        // The four positions belong to the machine, not to the recipe, so they
        // come from the motor table rather than from the material being run.
        // Form_SystemInit has filled mtSettingData from MOTOR_COMMON long before
        // the first recipe load, so this shows what the motor screen shows.
        public void LoadScanPositionsFromMotorTable()
        {
            if (ScanTriggerToUiThread(LoadScanPositionsFromMotorTable)) return;

            int nAxis = (int)ScanTriggerAxis;
            if (MmiGV.mtSettingData == null) return;

            double[] adPos = MmiGV.mtSettingData[nAxis].dPosArray;
            if (adPos == null || adPos.Length <= ScanTriggerIdxLast) return;

            // Index 51 holds the trigger start the lead-in moved earlier; the
            // panel shows the one the operator typed, where the image starts.
            txtScanTrigMotionStart.Text = adPos[ScanTriggerIdxFirst    ].ToString("F3");
            txtScanTrigStart.Text       = (adPos[ScanTriggerIdxFirst + 1] + CSystemConfig.VisionScanLeadInAppliedMm).ToString("F3");
            txtScanTrigEnd.Text         = adPos[ScanTriggerIdxFirst + 2].ToString("F3");
            txtScanTrigMotionEnd.Text   = adPos[ScanTriggerIdxFirst + 3].ToString("F3");
        }

        private void ScanTriggerInput_TextChanged(object sender, EventArgs e)
        {
            bScanTriggerWatch = false;
            InvalidateScanRecipe();
            ClearScanTriggerDisplay();
            lblScanTrigResult.Text = "-";
        }

        // adPosMM comes back in index order - 50, 51, 52, 53 - which is also the
        // order the stage passes them in.
        private bool TryReadScanTriggerRecipe(out double[] adPosMM, out double dPitch,
                                              out double dSpeed, out double dPulseUs,
                                              out uint uCycles)
        {
            adPosMM = null;
            dPitch = dSpeed = dPulseUs = 0.0;
            uCycles = ScanTriggerCyclesMin;

            double[] adPos = new double[ScanTriggerIdxCount];
            if (!double.TryParse(txtScanTrigMotionStart.Text, out adPos[0])) return false;
            if (!double.TryParse(txtScanTrigStart.Text,       out adPos[1])) return false;
            if (!double.TryParse(txtScanTrigEnd.Text,         out adPos[2])) return false;
            if (!double.TryParse(txtScanTrigMotionEnd.Text,   out adPos[3])) return false;

            if (!double.TryParse(txtScanTrigPitch.Text, out dPitch))   return false;
            if (!double.TryParse(txtScanTrigSpeed.Text, out dSpeed))   return false;
            if (!double.TryParse(txtScanTrigPulse.Text, out dPulseUs)) return false;

            if (!uint.TryParse(txtScanTrigCycles.Text, out uCycles)) return false;
            if (uCycles < ScanTriggerCyclesMin) return false;
            if (uCycles > ScanTriggerCyclesMax) return false;

            adPosMM = adPos;
            return true;
        }

        // The lead-in box: mm, 0 .. VisionScanLeadInMaxMm.
        private bool TryReadScanLeadIn(out double dLeadMm)
        {
            if (!double.TryParse(txtScanTrigLeadIn.Text, out dLeadMm)) return false;
            return dLeadMm >= 0.0 && dLeadMm <= CSystemConfig.VisionScanLeadInMaxMm;
        }

        // Lines the lead-in adds to the top of the image, for VISION to cut:
        // the lead-in SEQ is running with over the pitch SEQ holds. Never the
        // whole scan.
        private int ScanLeadInLines(int nLineCount)
        {
            if (MmiGV.pShMem == null) return 0;
            double dPitchMm = MmiGV.pShMem.RScanTriggerDisplay.dRecipePitch;
            if (dPitchMm <= 0.0 || CSystemConfig.VisionScanLeadInAppliedMm <= 0.0) return 0;
            int n = (int)Math.Round(CSystemConfig.VisionScanLeadInAppliedMm / dPitchMm);
            return (n > 0 && n < nLineCount) ? n : 0;
        }

        // The scan geometry - four positions and the speed they are run at - into
        // motor index table entries 50..53. This is the only copy: SEQ reads the
        // positions out of the same table to work out the trigger block, and the
        // motor screen edits the same rows, so there is nothing to keep in sync
        // afterwards.
        //
        // Five copies of it have to move together all the same, because each one
        // is read by something different:
        //
        //   WMotorData      what SEQ runs on, until the program restarts
        //   MOTOR_COMMON    what survives the restart
        //   mtSettingData   what the motor screen's SETTING columns are painted from
        //   mtData          pulses, what the motor screen writes back out
        //   RMotorData      what the motor screen's CURRENT columns are painted from
        //
        // CMD_WRITE_MOTORDATA replaces the whole hundred entry array, so sending
        // this side's own copy would overwrite anything SEQ holds that this copy
        // does not know about. Read SEQ's array back first and change only the
        // four, which is the difference between writing four numbers and
        // rewriting the table.
        private bool WriteScanGeometryToMotorTable(double[] adPosMM, double dSpeedMmS)
        {
            int nAxis = (int)ScanTriggerAxis;
            if (MmiGV.pShMem == null) return false;
            if (!MmiGV.pShMem.GetMotorData(nAxis)) return false;

            double dRate   = MmiGV.mtConfigData[nAxis].uPulseRate;
            double dVelPul = dSpeedMmS * dRate;

            for (int i = 0; i < 100; i++)
            {
                MmiGV.pShMem.WMotorData.uPos[i] = MmiGV.pShMem.RMotorData[nAxis].uPos[i];
                MmiGV.pShMem.WMotorData.uVel[i] = MmiGV.pShMem.RMotorData[nAxis].uVel[i];
            }
            for (int i = ScanTriggerIdxFirst; i <= ScanTriggerIdxLast; i++)
            {
                double dPosMM  = adPosMM[i - ScanTriggerIdxFirst];
                double dPosPul = dPosMM * dRate;

                MmiGV.pShMem.WMotorData.uPos[i] = dPosPul;
                MmiGV.pShMem.WMotorData.uVel[i] = dVelPul;

                MmiGV.mtSettingData[nAxis].dPosArray[i]   = dPosMM;
                MmiGV.mtSettingData[nAxis].dSpeedArray[i] = dSpeedMmS;
                MmiGV.mtData[nAxis].iPosArray[i]          = dPosPul;
                MmiGV.mtData[nAxis].iSpeedArray[i]        = dVelPul;
            }

            MmiGV.pShMem.WMotorData.uAxisNo = nAxis;
            if (!MmiGV.pShMem.SetMotorData()) return false;

            // Read it straight back. This refills RMotorData, which is what the
            // motor screen's CURRENT columns are painted from, so they show the
            // new geometry now instead of on whatever poll comes next - and a
            // write that did not take is visible here rather than looking like
            // it did.
            if (!MmiGV.pShMem.GetMotorData(nAxis)) return false;

            // One pulse of slack: these are doubles carrying whole pulse counts,
            // so anything larger than that is the write not having taken.
            for (int i = ScanTriggerIdxFirst; i <= ScanTriggerIdxLast; i++)
            {
                double dPosPul = adPosMM[i - ScanTriggerIdxFirst] * dRate;

                if (Math.Abs(MmiGV.pShMem.RMotorData[nAxis].uPos[i] - dPosPul) > 1.0) return false;
                if (Math.Abs(MmiGV.pShMem.RMotorData[nAxis].uVel[i] - dVelPul) > 1.0) return false;
            }

            // MOTOR_COMMON row i holds array entry i + 50. ITEM is left alone:
            // the row names are the motor screen's to give.
            for (int i = ScanTriggerIdxFirst; i <= ScanTriggerIdxLast; i++)
            {
                // InvariantCulture: a locale with a comma decimal separator
                // writes "198,9" and SQLite rejects the statement in silence.
                string strAxis = string.Format("{0:D2}", nAxis + 1);
                string strSQL = "UPDATE MOTOR_COMMON SET "
                              + " POS" + strAxis + "="
                              + "'" + adPosMM[i - ScanTriggerIdxFirst].ToString(CultureInfo.InvariantCulture) + "'" + ","
                              + " SPD" + strAxis + "="
                              + "'" + dSpeedMmS.ToString(CultureInfo.InvariantCulture) + "'"
                              + " WHERE IDX=" + (i - ScanTriggerIdxFirst).ToString(CultureInfo.InvariantCulture);
                SQLiteDB.Execute(strSQL);
            }

            // The SETTING columns are painted from mtSettingData, and only when
            // something asks - nothing polls them, and opening the screen does
            // not either. Without this the motor screen keeps showing the old
            // numbers beside a CURRENT column that has already moved on, which is
            // the two columns disagreeing about a value neither of them is wrong
            // about.
            if (MmiGV.frmMain != null && MmiGV.frmMain.frmMotorSetting != null)
            {
                MmiGV.frmMain.frmMotorSetting.RefreshData();
            }
            return true;
        }

        // Everything SEQ owns. The four positions are not touched here - they are
        // typed, not read back, and clearing what the operator is in the middle
        // of entering would be its own bug. The result row is not touched either:
        // it carries the outcome of the last action and the caller writes it
        // straight after.
        private void ClearScanTriggerDisplay()
        {
            // Nothing has been read back, so the row carries the caption the
            // selected mode will fill it with rather than the last one's.
            lblcapScanTrigR3.Text = (ScanTriggerMode() == ScanTriggerModeTimer)
                                  ? "Act Speed" : "Enc Count";

            lblScanTrigRate.Text   = "-";
            lblScanTrigLines.Text  = "-";
            lblScanTrigTime.Text   = "-";
            lblScanTrigCounts.Text = "-";
            lblScanTrigState.Text  = "-";
        }

        // The panel reads mm, mm, um, mm/s and us because that is how the
        // operator thinks about a scan. Pixel Res is the along-scan resolution -
        // one line per that much travel - and it has to match the cross-scan
        // resolution or the image comes out stretched. The pulse width is
        // whatever the camera datasheet asks for. The shared memory recipe is mm
        // and mm/s throughout, with the pulse width left in us.
        private bool SendScanTriggerRecipe(double dPitchUm, double dSpeed,
                                           double dPulseUs, uint uCycles)
        {
            MmiGV.pShMem.WScanTriggerRecipe.uAxisNo       = ScanTriggerAxis;
            MmiGV.pShMem.WScanTriggerRecipe.dPitch        = dPitchUm / 1000.0;
            MmiGV.pShMem.WScanTriggerRecipe.dSpeed        = dSpeed;
            MmiGV.pShMem.WScanTriggerRecipe.dPulseWidthUS = dPulseUs;
            MmiGV.pShMem.WScanTriggerRecipe.uTriggerMode  = ScanTriggerMode();
            MmiGV.pShMem.WScanTriggerRecipe.uVisionMode   = ScanTriggerVisionMode();
            MmiGV.pShMem.WScanTriggerRecipe.uCycles       = uCycles;

            // Reserved in the struct and unused until an approach profile exists.
            MmiGV.pShMem.WScanTriggerRecipe.dAccel     = 0.0;
            MmiGV.pShMem.WScanTriggerRecipe.dDecel     = 0.0;
            MmiGV.pShMem.WScanTriggerRecipe.nDirection = 0;

            return MmiGV.pShMem.SetScanTriggerRecipe();
        }

        private static string ScanTriggerValidateText(int nCode)
        {
            switch (nCode)
            {
                case 0:  return "OK";
                case 1:  return "AXIS";
                case 2:  return "RANGE";
                case 3:  return "PITCH";
                case 4:  return "SPEED";
                case 5:  return "PITCH FRAC";
                case 6:  return "SPEED MAX";
                case 7:  return "LINE COUNT";
                case 8:  return "NO COUNTER";
                case 9:  return "PULSE RATE";
                case 10: return "NOT HOMED";
                case 11: return "PULSE W";
                case 12: return "IDX 50-53";
                case 13: return "LINE RATE";
                case 14: return "AXIS MOVING";
                case 15: return "CYCLES";
                default: return nCode.ToString();
            }
        }

        // The state with the round trip beside it, for a repeat run. "RUN" on
        // its own says nothing about how far through ten passes the stage is.
        // One round trip is the usual case and needs no counter.
        private static string ScanTriggerStateText(int nState, int nCycle, int nCycleCount)
        {
            string strState = ScanTriggerStateText(nState);

            if (nCycleCount > 1 && nCycle > 0)
            {
                strState += " " + nCycle.ToString() + "/" + nCycleCount.ToString();
            }
            return strState;
        }

        private static string ScanTriggerStateText(int nState)
        {
            switch (nState)
            {
                case 0: return "IDLE";
                case 1: return "GOTO START";
                case 2: return "WAIT START";
                case 3: return "ARM";
                case 4: return "RUN";
                case 5: return "WAIT END";
                case 6: return "DISARM";
                case 7: return "DONE";
                case 8: return "ABORTED";
                case 9: return "OUT TEST";
                case 10: return "RETURN";
                case 11: return "WAIT RETURN";
                case 12: return "WAIT VISION";
                default: return nState.ToString();
            }
        }

        // Reads shared memory, so it blocks; only a button press calls it.
        // Returns the validate code, or -1 when the display could not be read.
        private int RefreshScanTriggerDisplay()
        {
            if (MmiGV.pShMem == null) return -1;
            if (!MmiGV.pShMem.GetScanTriggerDisplay()) return -1;

            RenderScanTriggerDisplay();
            return MmiGV.pShMem.RScanTriggerDisplay.nValidateCode;
        }

        // Paints whatever CSharedMemory last read. Touches no shared memory, so
        // the comm thread can drive it through Invoke. UI thread only.
        public void RenderScanTriggerDisplay()
        {
            if (ScanTriggerToUiThread(RenderScanTriggerDisplay)) return;

            if (MmiGV.pShMem == null) return;

            SharedMemDll.SCANTRIGGER_DISPLAY d = MmiGV.pShMem.RScanTriggerDisplay;

            // kHz on screen, Hz on the wire - a 16K scan runs in the tens of
            // thousands and reads better with the exponent taken out.
            lblScanTrigRate.Text = (d.dLineRate / 1000.0).ToString("F3");
            lblScanTrigTime.Text = d.dScanTime.ToString("F2");
            lblScanTrigState.Text = ScanTriggerStateText(d.nState, d.nCycle, d.nCycleCount);

            // The four positions are deliberately not painted from d. SET wrote
            // them into the table that d was read out of, so they already agree,
            // and this runs on every poll - it would overwrite whatever the
            // operator is part way through typing for the next scan.

            // Before a run there is only the expected count; once the counter has
            // been read back, show what actually came out against it.
            lblScanTrigLines.Text = (d.nTriggerCount >= 0)
                ? d.nTriggerCount.ToString() + " / " + d.nLineCount.ToString()
                : d.nLineCount.ToString();

            // A pitch that is not a whole number of encoder counts is the one
            // thing the operator can fix by changing a number, so mark it.
            // This row means something different in each mode, caption included.
            //
            // PERIODIC is quantised by the encoder, so it shows the pitch in
            // encoder counts and marks it when that is not a whole number -
            // the thing that gets the recipe refused.
            //
            // TIMER does not use the encoder at all, so counts would be a
            // number with no consequence. What the operator needs there is the
            // speed the stage is actually being run at, which is NOT the one
            // they typed: the board's rate points are a fixed clock divided by
            // a whole number, so SEQ takes the rate it can really have and
            // drives the stage at pitch x that rate, keeping the pitch exact.
            //
            // 253,164.56 Hz comes with 199.7468 mm/s against an entered 200.00,
            // and the entered box keeps saying 200.00 because it is an input.
            // Without this the difference was only visible as Scan Time moving.
            //
            // The rate itself is already on the Line Rate row above, so showing
            // it here as well was saying one thing twice and the other not at
            // all.
            if (d.nTriggerMode == (int)ScanTriggerModeTimer)
            {
                lblcapScanTrigR3.Text  = "Act Speed";
                lblScanTrigCounts.Text = d.dSpeedAdjusted.ToString("F4");
            }
            else
            {
                lblcapScanTrigR3.Text  = "Enc Count";
                lblScanTrigCounts.Text = d.dPitchCounts.ToString("F2")
                                       + (d.bPitchIsInteger ? "" : " !");
            }

            // The cycle has settled, so stop following it and leave the last
            // reading on screen.
            if (d.nState == 7 || d.nState == 8)          // DONE, ABORTED
            {
                bScanTriggerWatch = false;
                lblScanTrigResult.Text = (d.nState == 7) ? "DONE" : "ABORTED";
                SetScanRunning(false);
            }

            // Last, so it overrides whatever the rest of this wrote.
            //
            // Every number above is derived from the recipe SEQ is holding,
            // which is not necessarily the one in the boxes. A SET that never
            // landed leaves a set of numbers that agree with each other and
            // with nothing the operator typed, and reads exactly like a good
            // measurement - which is what has made the last several faults
            // impossible to tell apart without a console. SEQ echoes its recipe
            // back so the panel can say it instead.
            //
            // START sends the panel's recipe itself when this is so, so the
            // cell only says that it will.
            if (!ScanTriggerRecipeMatchesPanel(d))
            {
                lblScanTrigResult.Text = "CHANGED";
                InvalidateScanRecipe();
            }
        }

        // True when what SEQ says it is holding is what the panel is showing.
        // Compared loosely: these have been through two round trips and the
        // boxes carry three or four decimals, so an exact test would report a
        // mismatch that is not one.
        private bool ScanTriggerRecipeMatchesPanel(SharedMemDll.SCANTRIGGER_DISPLAY d)
        {
            double[] adPos;
            double dPitchUm, dSpeed, dPulseUs;
            uint uCycles;

            // A box that will not parse is somebody typing, not a mismatch
            // worth shouting about - SET refuses it with BAD NUMBER anyway.
            if (!TryReadScanTriggerRecipe(out adPos, out dPitchUm, out dSpeed, out dPulseUs,
                                          out uCycles))
            {
                return true;
            }
            if (d.dRecipePitch <= 0.0)
            {
                return true;      // SEQ has not been given a recipe yet
            }

            return Math.Abs(d.dRecipePitch * 1000.0 - dPitchUm) < 0.0005
                && Math.Abs(d.dRecipeSpeed - dSpeed)            < 0.005
                && Math.Abs(d.dRecipePulseUS - dPulseUs)        < 0.005
                && d.nTriggerMode == (int)ScanTriggerMode()
                && d.nVisionMode  == (int)ScanTriggerVisionMode()
                && d.nCycleCount  == (int)uCycles;
        }

        // Called by the comm thread after several reads in a row have failed.
        // Distinct from the "NO LINK" a button press reports, and deliberately
        // so. They are different faults with different answers, and while both
        // said NO LINK the screen could not tell them apart:
        //
        //   NO LINK    a command this operator just sent did not get through
        //   POLL LOST  SET succeeded, then the background poll stopped being
        //              answered - so the numbers on screen are the last good
        //              reading and START has been switched off
        //
        // POLL LOST with a fully populated display is the case that had us
        // looking at the recipe: the recipe was fine and was accepted, and the
        // link died afterwards.
        public void ScanTriggerLinkLost()
        {
            if (ScanTriggerToUiThread(ScanTriggerLinkLost)) return;

            bScanTriggerWatch = false;
            SetScanRunning(false);
            lblScanTrigResult.Text = "POLL LOST";
        }

        // SEQ said through its event channel (CThreadSeqEvent) that the cycle
        // ended. bRead says the display was read just now; if SEQ had already
        // gone back to IDLE that read shows IDLE, so the end state is written
        // over it.
        public void ScanTriggerFinished(int nState, bool bRead)
        {
            if (ScanTriggerToUiThread(() => ScanTriggerFinished(nState, bRead))) return;

            if (bRead) RenderScanTriggerDisplay();
            bScanTriggerWatch = false;
            if (frmMain != null && frmMain.frmVision != null)
                frmMain.frmVision.ScanFinished(nState, (bRead && MmiGV.pShMem != null) ? MmiGV.pShMem.RScanTriggerDisplay.nTriggerCount : -1);
            lblScanTrigState.Text = ScanTriggerStateText(nState);
            lblScanTrigResult.Text = (nState == 7) ? "DONE" : "ABORTED";
            SetScanRunning(false);
        }

        private void btnScanTrigSet_Click(object sender, EventArgs e)
        {
            ApplyScanTriggerRecipe();
        }

        // SET: checks the panel, writes the geometry, sends the recipe and
        // confirms SEQ is holding it. Returns SEQ's validate code, 0 when it
        // accepted the recipe, or -1 when it never got that far; the result
        // cell says which. START calls this too, when the panel's recipe is
        // not the one SEQ last accepted.
        private int ApplyScanTriggerRecipe()
        {
            double[] adPos;
            double dPitch, dSpeed, dPulseUs;
            uint uCycles;

            bScanTriggerWatch = false;
            InvalidateScanRecipe();

            if (!TryReadScanTriggerRecipe(out adPos, out dPitch, out dSpeed, out dPulseUs,
                                          out uCycles))
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "BAD NUMBER";
                return -1;
            }

            // Only the checks that need no machine knowledge. Everything else -
            // whether the pitch is a whole number of encoder counts, whether the
            // speed fits the axis, whether the axis is homed - is SEQ's to judge.
            if (dPitch <= 0.0 || dSpeed <= 0.0 || dPulseUs <= 0.0)
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "BAD RANGE";
                return -1;
            }

            // 50 <= 51 < 52 <= 53, the same test SEQ makes. It is made here as
            // well because the write happens first: an out of order set would
            // otherwise land in the motor table and stay there, refused.
            // Zero length run-up or run-out is allowed - that is a scan with no
            // room to accelerate outside the block - but the block itself has to
            // have length.
            if (adPos[1] <  adPos[0] ||
                adPos[2] <= adPos[1] ||
                adPos[3] <  adPos[2])
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "BAD ORDER";
                return -1;
            }

            // The lead-in: the trigger starts this much before the typed
            // trigger start, still inside the run-up, and VISION cuts the
            // lines it adds. Index 51 gets the moved value; the panel keeps
            // showing the typed one.
            double dLeadMm;
            if (!TryReadScanLeadIn(out dLeadMm))
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "BAD LEAD-IN";
                return -1;
            }
            if (adPos[1] - dLeadMm < adPos[0])
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "BAD LEAD-IN";
                MessageBox.Show("Lead-in이 가속 구간보다 깁니다.\n\n"
                              + "Motion Start  : " + adPos[0].ToString("F3") + " mm\n"
                              + "Trigger Start : " + adPos[1].ToString("F3") + " mm\n"
                              + "Lead-in       : " + dLeadMm.ToString("F3") + " mm\n\n"
                              + "트리거가 " + (adPos[1] - dLeadMm).ToString("F3") + " mm 에서 시작해야 하는데,\n"
                              + "이는 Motion Start보다 앞입니다. Motion Start를 앞당기거나\n"
                              + "Lead-in을 줄이십시오.",
                                "SCAN TRIGGER", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return -1;
            }
            double[] adPosSent = (double[])adPos.Clone();
            adPosSent[1] = adPos[1] - dLeadMm;

            // Persist before sending. The refusals SEQ can still raise - not homed,
            // no counter, speed beyond the axis - are machine states, not bad
            // numbers, and the operator should not lose what they typed to one.
            CRecipeCtl.CurMaterialRcp.ScanPixelRes  = dPitch;
            CRecipeCtl.CurMaterialRcp.ScanSpeed     = dSpeed;
            CRecipeCtl.CurMaterialRcp.ScanPulseWidth = dPulseUs;
            CRecipeCtl.CurMaterialRcp.SaveScanTrigger();

            if (MmiGV.pShMem == null)
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "NO LINK";
                return -1;
            }

            // The geometry goes into the motor index table before the recipe
            // goes to SEQ, because that table is what SEQ judges the recipe
            // against - the line rate and the line count it sends back are
            // worked out from these very positions.
            if (!WriteScanGeometryToMotorTable(adPosSent, dSpeed))
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "NO LINK";
                return -1;
            }
            CSystemConfig.VisionScanLeadInMm        = dLeadMm;
            CSystemConfig.VisionScanLeadInAppliedMm = dLeadMm;
            CSystemConfig.SaveScanLeadIn();

            // Send it, then check SEQ is holding what was sent.
            //
            // SetScanTriggerRecipe() returning true means the round trip
            // completed, not that SEQ took the recipe. Trusting it left the
            // panel filled with the previous recipe's answers - after one scan,
            // changing the speed changed nothing, and every number on screen
            // still agreed with every other one. SEQ echoes its recipe back
            // now, so the write can be confirmed rather than assumed, and
            // retried when it is not.
            //
            // Writing the same recipe twice is harmless, which is what makes
            // the retry safe.
            int nCode = -1;
            bool bHeld = false;

            for (int k = 0; k < ScanTriggerTries && !bHeld; k++)
            {
                if (!SendScanTriggerRecipe(dPitch, dSpeed, dPulseUs, uCycles))
                {
                    continue;
                }

                nCode = RefreshScanTriggerDisplay();
                if (nCode < 0)
                {
                    continue;
                }

                bHeld = ScanTriggerRecipeMatchesPanel(MmiGV.pShMem.RScanTriggerDisplay);
            }

            if (nCode < 0)
            {
                ClearScanTriggerDisplay();
                lblScanTrigResult.Text = "NO LINK";
                return -1;
            }

            // The link is up and SEQ answered, but it is answering about a
            // different recipe. Saying so is the whole point of the echo: this
            // used to be indistinguishable from a good SET.
            if (!bHeld)
            {
                lblScanTrigResult.Text = "SET FAILED";
                return -1;
            }

            lblScanTrigResult.Text = ScanTriggerValidateText(nCode);

            // "PULSE W" in a 150 pixel cell says which number is wrong and
            // nothing else. The operator can only fix it knowing what it is
            // being measured against, so say so.
            if (nCode == 11) ShowScanTriggerPulseWidthRefusal(dPulseUs);
            if (nCode == 5)  ShowScanTriggerPitchRefusal(dPitch);
            if (nCode == 15) ShowScanTriggerCyclesRefusal();

            // SEQ accepted it, so START can send the cycle without another SET,
            // and the state row is worth following from here on. SEQ's own
            // state also settles whether a cycle is still running.
            bScanRecipeAccepted = (nCode == 0);
            SetScanRunning(ScanTriggerStateIsRunning(MmiGV.pShMem.RScanTriggerDisplay.nState));
            bScanTriggerWatch = true;
            return nCode;
        }

        // The cycle states, as SEQ reports them in nState: 1..6 are the scan
        // itself, 10..12 the return and the wait for VISION. 0 is IDLE, 7 DONE,
        // 8 ABORTED, 9 the output self test - none of those is a scan that this
        // START set going.
        private static bool ScanTriggerStateIsRunning(int nState)
        {
            return (nState >= 1 && nState <= 6) || (nState >= 10 && nState <= 12);
        }

        // START lives on the VISION screen now, so this reports what happened
        // instead of only painting this screen's result cell: the operator who
        // pressed it is looking at the camera image, not at this panel.
        public bool StartScan(out string strResult)
        {
            if (MmiGV.pShMem == null)
            {
                strResult = "NO LINK";
                lblScanTrigResult.Text = strResult;
                return false;
            }

            // No SET needed before every scan. When the panel holds the recipe
            // SEQ last accepted, START goes straight on; when it does not (a
            // value was edited, the recipe was loaded, SEQ was restarted) START
            // does the SET itself first, with SET's checks and refusals, and
            // goes on only if SEQ accepted it. SEQ's echo is read fresh, not
            // taken from the last poll: SEQ may have been restarted since.
            if (!bScanRecipeAccepted ||
                RefreshScanTriggerDisplay() < 0 ||
                !ScanTriggerRecipeMatchesPanel(MmiGV.pShMem.RScanTriggerDisplay) ||
                MmiGV.pShMem.RScanTriggerDisplay.dRecipePitch <= 0.0)
            {
                int nSetCode = ApplyScanTriggerRecipe();
                if (nSetCode != 0)
                {
                    strResult = "SET " + lblScanTrigResult.Text;
                    return false;
                }
            }

            // With the VISION scan link on, the line scan grabber is armed and
            // SEQ told so before the START: SEQ waits at the start position
            // for that ready, so the first lines are not lost.
            //
            // VISION offline with the link on: the scan can still be run for
            // the trigger alone (an oscilloscope check), if asked to. SEQ is
            // not waiting for an offline VISION, so it goes like a link-off scan.
            string strVision;
            if (ScanTriggerVisionIsSkip())
            {
                // SKIP: the stage alone. Nothing is armed here, so none of the
                // refusals below have anything to cancel.
                if (frmMain != null && frmMain.frmVision != null)
                {
                    frmMain.frmVision.ScanMotorOnly();
                }
            }
            else if (frmMain != null && frmMain.frmVision != null && frmMain.frmVision.LinkOnButOffline)
            {
                if (MessageBox.Show(CLanguage.Text("VISION is offline.\nRun this scan for the trigger only, without VISION?\n(SCAN LINK stays on; the next scan waits for VISION again.)"),
                                    "SCAN TRIGGER", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    strResult = "VISION";
                    lblScanTrigResult.Text = strResult;
                    return false;
                }
                frmMain.frmVision.ScanWithoutVision();
            }
            else if (frmMain != null && frmMain.frmVision != null &&
                     !frmMain.frmVision.PrepareForScan(MmiGV.pShMem.RScanTriggerDisplay.nLineCount,
                                                       ScanLeadInLines(MmiGV.pShMem.RScanTriggerDisplay.nLineCount),
                                                       MmiGV.pShMem.RScanTriggerDisplay.dLineRate,
                                                       out strVision))
            {
                strResult = "VISION";
                lblScanTrigResult.Text = strResult;
                MessageBox.Show(strVision, "SCAN TRIGGER", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            bool bSent = false;
            for (int k = 0; k < ScanTriggerTries && !bSent; k++)
            {
                bSent = MmiGV.pShMem.SetScanTriggerStart();
            }

            // An unanswered START is not the same as a START that never
            // arrived. SetScanTriggerStart only reports that no reply came
            // back inside the DLL's 500 ms window, and SEQ answers a command
            // only after its handler returns. Treating that as "not sent" and
            // cancelling cost us a scan that was already moving: the stage
            // ran the block while VISION had been un-armed and the grabber
            // stopped, so the operator got no image and the word NO LINK.
            //
            // So ask SEQ what state it is in before concluding anything. A
            // cycle state means the START landed, whatever the reply did.
            if (!bSent)
            {
                int nSeen = -1;
                for (int k = 0; k < ScanTriggerTries && nSeen < 0; k++)
                {
                    if (MmiGV.pShMem.GetScanTriggerDisplay())
                        nSeen = MmiGV.pShMem.RScanTriggerDisplay.nState;
                }

                if (ScanTriggerStateIsRunning(nSeen))
                {
                    bScanTriggerWatch = true;
                    strResult = "START";
                    lblScanTrigResult.Text = strResult;
                    SetScanRunning(true);
                    return true;
                }

                if (frmMain != null && frmMain.frmVision != null) frmMain.frmVision.CancelScan();
                // nSeen < 0 is a link that answers nothing at all; a state SEQ
                // did report means the link is up and the START was lost.
                strResult = (nSeen < 0) ? "NO LINK" : "NO ANSWER";
                lblScanTrigResult.Text = strResult;
                return false;
            }

            // The command arriving is not the cycle starting. SEQ can take it
            // and still refuse - the axis not homed, the axis still moving -
            // and until now that refusal went to SEQ's console and nowhere
            // else, so the screen said START and the stage sat there.
            //
            // The state says which. ScanTriggerM() runs inside the command
            // handler, so by the time this round trip is back it has either
            // moved the state off IDLE or decided not to.
            int nState = -1;
            int nCode  = 0;
            for (int k = 0; k < ScanTriggerTries && nState < 0; k++)
            {
                if (MmiGV.pShMem.GetScanTriggerDisplay())
                {
                    nState = MmiGV.pShMem.RScanTriggerDisplay.nState;
                    nCode  = MmiGV.pShMem.RScanTriggerDisplay.nValidateCode;
                }
            }

            if (nState == 0)        // IDLE: it was heard, and nothing started
            {
                if (frmMain != null && frmMain.frmVision != null) frmMain.frmVision.CancelScan();
                bScanTriggerWatch = false;
                strResult = (nCode != 0) ? ScanTriggerValidateText(nCode) : "REFUSED";
                lblScanTrigResult.Text = strResult;
                ShowScanTriggerStartRefusal(nCode);
                return false;
            }

            bScanTriggerWatch = true;
            strResult = "START";
            lblScanTrigResult.Text = strResult;

            // A second press while the cycle runs only earns a refusal from SEQ
            // and a SEND COMMAND ERROR in its log. DONE or ABORTED turns START
            // back on, with no SET needed.
            SetScanRunning(true);
            return true;
        }

        // Code 15. VISION is armed for one scan, so a repeat run records only
        // its first pass. SEQ refuses it rather than let the other passes run
        // looking like scans.
        private void ShowScanTriggerCyclesRefusal()
        {
            MessageBox.Show("왕복 횟수가 2회 이상이면 VISION을 SKIP으로 두어야 합니다.\n\n"
                          + "VISION은 스캔 1회분만 준비되므로,\n"
                          + "2회차부터는 아무것도 기록되지 않습니다.\n\n"
                          + "VISION SKIP을 선택하거나 왕복 횟수를 1로 두십시오.",
                            "SCAN TRIGGER", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // The state row will read IDLE and the stage will not have moved, which
        // on its own says nothing about why. These are the reasons SEQ can have
        // that the recipe itself is fine.
        private void ShowScanTriggerStartRefusal(int nCode)
        {
            string strMsg;

            switch (nCode)
            {
                case 10:
                    strMsg = "축이 원점복귀되지 않았습니다.\n\n"
                           + "스캔은 절대위치(모터 인덱스 50~53)로 움직이므로\n"
                           + "원점이 잡혀 있어야 합니다. ALL HOME 실행 후\n"
                           + "다시 START 하십시오.";
                    break;
                case 14:
                    strMsg = "축이 아직 움직이고 있습니다.\n\n"
                           + "스캔 사이클이 축을 직접 구동하므로 정지 상태에서만\n"
                           + "시작할 수 있습니다. 정지 후 다시 START 하십시오.";
                    break;
                default:
                    strMsg = "SEQ가 START를 받았으나 사이클을 시작하지 않았습니다.\n\n"
                           + "판정 코드 " + nCode.ToString() + "\n\n"
                           + "SEQ 콘솔의 [SCANTRIGGER] 행에 사유가 있습니다.";
                    break;
            }

            MessageBox.Show(strMsg, "SCAN TRIGGER",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // Whether a START is possible right now: no cycle that START set going
        // is still running. A recipe SET does not have to come first any more
        // - START sends it itself when SEQ is not holding the panel's recipe -
        // so the only thing that takes START away is a scan in progress. The
        // button sits on the VISION screen, where the image the scan produces
        // appears; the state behind it belongs here, with the recipe.
        //
        // bScanRecipeAccepted: SEQ accepted the recipe now on the panel, so
        // START need not send it again. Any edit, a recipe load or SEQ holding
        // a different recipe clears it.
        private bool bScanRecipeAccepted = false;
        private bool bScanRunning = false;

        public bool ScanStartReady { get { return !bScanRunning; } }

        private void InvalidateScanRecipe()
        {
            bScanRecipeAccepted = false;
        }

        private void SetScanRunning(bool bRunning)
        {
            bScanRunning = bRunning;
            if (frmMain != null && frmMain.frmVision != null)
            {
                frmMain.frmVision.ScanStartReadyChanged(ScanStartReady);
            }
        }

        // STOP moved to VISION with START, so that a scan can be called off by
        // the person watching it go wrong. Reports back the same way StartScan
        // does; SEQ releases VISION's arming itself when the cycle reaches
        // ABORTED, so there is nothing to cancel here.
        public bool StopScan(out string strResult)
        {
            if (MmiGV.pShMem == null)
            {
                strResult = "NO LINK";
                lblScanTrigResult.Text = strResult;
                return false;
            }

            bool bSent = false;
            for (int k = 0; k < ScanTriggerTries && !bSent; k++)
            {
                bSent = MmiGV.pShMem.SetScanTriggerStop();
            }

            bScanTriggerWatch = bSent;
            strResult = bSent ? "STOP" : "NO LINK";
            lblScanTrigResult.Text = strResult;
            return bSent;
        }

        // SEQ refuses a pulse width under 1 us and one over 40 % of the line
        // period, and reports one code for both. The line period is what decides
        // which, and it came back in the display, so work out which bound was
        // crossed here rather than leaving the operator to.
        private void ShowScanTriggerPulseWidthRefusal(double dPulseUs)
        {
            if (MmiGV.pShMem == null) return;

            double dRateHz = MmiGV.pShMem.RScanTriggerDisplay.dLineRate;
            if (dRateHz <= 0.0) return;

            double dPeriodUs = 1000000.0 / dRateHz;
            double dMaxUs    = dPeriodUs * ScanTriggerPulseMaxDuty;

            string strMsg;
            if (dPulseUs > dMaxUs)
            {
                strMsg = "펄스폭이 듀티 40%를 넘었습니다.\n\n"
                       + "라인 주기 : " + dPeriodUs.ToString("F1") + " us  ("
                       + (dRateHz / 1000.0).ToString("F3") + " kHz)\n"
                       + "허용 최대 : " + dMaxUs.ToString("F1") + " us\n"
                       + "입력 값     : " + dPulseUs.ToString("F2") + " us  (듀티 "
                       + (dPulseUs / dPeriodUs * 100.0).ToString("F0") + " %)";
            }
            else
            {
                strMsg = "펄스폭이 최소값 " + ScanTriggerPulseMinUs.ToString("F0")
                       + " us 보다 좁습니다.\n\n"
                       + "입력 값 : " + dPulseUs.ToString("F2") + " us";
            }

            MessageBox.Show(strMsg, "SCAN TRIGGER",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // Commissioning aid. SEQ drives the trigger output pin directly for a
        // few seconds so it can be probed on CON1; nothing moves and no recipe
        // is needed, which is why this does not go through SET first.
        // "PITCH FRAC" in a 150 pixel cell says which number is wrong and
        // nothing else. This one has a second answer the operator cannot guess
        // at - the other mode will run it - so say both.
        private void ShowScanTriggerPitchRefusal(double dPitchUm)
        {
            if (MmiGV.pShMem == null) return;

            SharedMemDll.SCANTRIGGER_DISPLAY d = MmiGV.pShMem.RScanTriggerDisplay;

            double dRoundedUm = d.dPitchAchieved * 1000.0;

            string strMsg =
                "PERIODIC 모드는 엔코더 카운트 단위로만 트리거를 낼 수 있습니다.\n\n"
              + "입력 " + dPitchUm.ToString("F3") + " um "
              + "= " + d.dPitchCounts.ToString("F3") + " counts (정수 아님)\n"
              + "적용시 " + dRoundedUm.ToString("F3") + " um "
              + "(" + d.dPitchErrorNM.ToString("+0.0;-0.0") + " nm / line)\n\n"
              + "이 오차는 매 라인 같은 방향으로 쌓여 이미지 종횡비로 나타납니다.\n"
              + "그래서 반올림하지 않고 거부합니다.\n\n"
              + "TIMER 모드를 선택하면 이 값을 그대로 낼 수 있습니다. 주파수만\n"
              + "정수 Hz로 맞추고 속도를 미세 조정하므로 피치는 정확합니다.\n"
              + "대신 엔코더가 피치를 잡아주지 않으므로, 피치 정확도가\n"
              + "스테이지 속도 안정도에 직접 좌우됩니다.";

            MessageBox.Show(strMsg, "SCAN TRIGGER",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void btnScanTrigTest_Click(object sender, EventArgs e)
        {
            if (MmiGV.pShMem == null)
            {
                lblScanTrigResult.Text = "NO LINK";
                return;
            }

            bool bSent = false;
            for (int k = 0; k < ScanTriggerTries && !bSent; k++)
            {
                bSent = MmiGV.pShMem.SetScanTriggerTest();
            }

            // Follow it the same way a scan is followed, so the state row shows
            // OUT TEST and the count row counts the pulses as they go out.
            bScanTriggerWatch = bSent;
            lblScanTrigResult.Text = bSent ? "OUT TEST" : "NO LINK";
        }

        #endregion
    }
}
