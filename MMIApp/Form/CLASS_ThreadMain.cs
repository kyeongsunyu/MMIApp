using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Diagnostics;

namespace MMI
{
    class CThreadMain
    {
        enum eSCR : int
        {
            SCREEN_AUTO1 = 11,
            SCREEN_AUTO_TRIGGER = 12,
            SCREEN_AUTO_VISION = 13,

            SCREEN_MANUAL_LIST = 21,
            SCREEN_MANUAL_OP = 22,

            SCREEN_MOTOR_SETTING = 31,

            SCREEN_DATA = 41,
            SCREEN_SYSTEM_PARAM = 42,
            SCREEN_USE_SKIP = 43,
            SCREEN_LAMP_BUZZER = 44,
            SCREEN_USER_REGIST = 45,
            SCREEN_MOTOR_CFG = 46,

            SCREEN_IO = 51,
            SCREEN_DM_BIT = 52,

            SCREEN_ALARM = 61,
        }

        private static uint m_iLampStatus = 0;
        private static uint m_iRunning = 0;
        private static uint m_iDeviceNo = 0;
        private static uint bfUseSkip1 = 0;
        private static uint bfUseSkip2 = 0;

        private static int m_iCurrIndex = 0;
        private static double m_dCurrPos = 0.0;
        private static int m_iNextIndex = 0;
        private static double m_dNextPos = 0.0;

        // A scan trigger read that comes back empty is a lost round, not a lost
        // link: MemPort gives up after 500ms and this thread is contending with
        // itself for the same mutex. Only a run of them means SEQ is gone.
        private const int ScanTriggerMissLimit = 20;

        // The engineer screen's live counter. Five reads a second is enough
        // to watch a scan go by, and keeps this thread's share of the comm
        // mutex small next to the nineteen round trips it already makes.
        private static readonly Stopwatch m_swScanTriggerEngineer = Stopwatch.StartNew();
        private const int ScanTriggerEngineerPeriodMs = 200;
        private static int m_iScanTriggerEngineerMiss = 0;

        // The motor strip on the VISION screen, at the same five reads a
        // second. It is one round trip, not the engineer screen's nineteen.
        private static readonly Stopwatch m_swVisionMotor = Stopwatch.StartNew();
        private const int VisionMotorPeriodMs = 200;

        
        public static void ExecuteMainThred()
        {
            while (!MmiGV.bProgramExit)
            {
                if (CommonRoutine())
                {
                    if (MmiGV.bMMIReady && MmiGV.bInitSystem)
                    {
                        ScreenRefresh();
                    }
                }
                Thread.Sleep(1);
            }
            Trace.WriteLine("GUI Main Thread Close..");
        }

        private static bool CommonRoutine()
        {
            bool bRet = false;

            if (MmiGV.pShMem.IsGetDM() && MmiGV.pShMem.GetDM(0, 300, MmiGV.dmData.DMValue))
            {
                #region SYSTEM_INITIALIZE
                if (MmiGV.pShMem.GetDM(6)==1 || MmiGV.bMMIReady == false)
                {
                    // SEQ is asking to be initialized. Where the operator happens
                    // to be standing is no reason not to answer, so this no longer
                    // tests the screen first.
                    //
                    // It used to run only while AUTO (11) or TRIGGER (12) was up,
                    // and from anywhere else it clicked the AUTO menu button and
                    // waited for the next pass to find itself on 11. But that button
                    // opens the AUTO group's LAST screen, not its first. With VISION
                    // (13) in the group, standing on VISION meant the click reopened
                    // VISION, the test failed again, and the loop clicked for ever:
                    // the whole of MTCFG - pulse rate, max speed, jog and home speed
                    // - never reached SEQ, which went on using the values compiled
                    // into FUNC_Init, while a click was posted to the UI thread every
                    // millisecond.
                    MmiGV.frmMain.frm_SystemInit.SystemInitialize();

                    MmiGV.pShMem.SetDM(6, 0);
                    MmiGV.bMMIReady = true;

                    // Then land on AUTO, through the ordinary screen change rather
                    // than by assigning iScreenNo. The old code set the variable to
                    // 11 without showing screen 11, so an initialize from TRIGGER
                    // left ScreenRefresh polling AUTO while TRIGGER was on display.
                    MmiGV.frmMain.btnMenuAuto.Invoke(new Action(() =>
                    {
                        MmiGV.frmMain.ShowScreen((int)MmiGV.eSCRNO.AUTO1, false);
                    }));
                }
                #endregion SYSTEM_INITIALIZE

                #region LAMP_STATUS_REFRESH
                if (MmiGV.dmData.DMValue[1] != m_iLampStatus)
                {
                    try
                    {
                        LampStatusRefresh();
                    }
                    catch (Exception e)
                    {
                        e.Message.ToString();
                    }
                }
                m_iLampStatus = MmiGV.dmData.DMValue[1];
                #endregion LAMP_STATUS_REFRESH

                #region ERROR_CODE_REFRESH
                MmiGV.iErrorCode = MmiGV.pShMem.GetDM(3);
                if (MmiGV.iPrevErrorCode != MmiGV.iErrorCode)
                {
                    try

                    {
                        ErrorRefresh();
                    }
                    catch (Exception e)
                    {
                        e.Message.ToString();
                    }
                }
                MmiGV.iPrevErrorCode = MmiGV.iErrorCode;
                #endregion ERROR_CODE_REFRESH

                #region MTBA_COLLECTION_REFRESH
                if (MmiGV.dmData.DMValue[5] != m_iRunning)
                {
                    try
                    {
                        MTBACollectionRefresh();
                    }
                    catch (Exception e)
                    {
                        e.Message.ToString();
                    }
                }

                m_iRunning = MmiGV.dmData.DMValue[5];
                #endregion MTBA_COLLECTION_REFRESH

                #region DEVICE_SELECTION_REFRESH

                if (MmiGV.dmData.DMValue[10] != m_iDeviceNo)
                {
                    try
                    {
                        DeviceSelectionRefresh();
                    }
                    catch (Exception e)
                    {
                        e.Message.ToString();
                    }
                }
                m_iDeviceNo = MmiGV.dmData.DMValue[10];
                #endregion DEVICE_SELECTION_REFRESH

                #region MACHINE_STATUS_REFRESH
                try
                {
                    MachineStatusRefresh();
                }
                catch (Exception e)
                {
                    e.Message.ToString();
                }
                #endregion MACHINE_STATUS_REFRESH

            }
            bRet = true;
            return bRet;
        }

        private static void LampStatusRefresh()
        {

        }
        // The alarm banner shows the name from the alarm table. The trouble
        // shooting text stays on the alarm screen, one click away.
        private static void ErrorRefresh()
        {
            if (MmiGV.iErrorCode == 0)
            {
                MmiGV.frmMain.ShowAlarm(0, "", "");
                return;
            }

            var errbuff = new MmiGV.TErrorBuff();
            if (MmiGV.dicErrorList.TryGetValue((int)MmiGV.iErrorCode, out errbuff))
            {
                MmiGV.frmMain.ShowAlarm(MmiGV.iErrorCode, errbuff.name, "");
            }
            else
            {
                MmiGV.frmMain.ShowAlarm(MmiGV.iErrorCode, "Unknown alarm", "");
            }
        }

        private static void MTBACollectionRefresh()
        {
            string strSQL;

            strSQL = $"UPDATE TRACKING SET DTIME ={MmiGV.tmDownTime.Elapsed}, EMARK = NULL WHERE EMARK = '**';";
            SQLiteDB.Execute(strSQL);

            strSQL = "INSERT INTO TRACKING (RCODE, RSTAT, LOTNO, SDATE, DTIME, EMARK) ";
            strSQL += " VALUES (";
            switch (MmiGV.dmData.DMValue[5])
            {
                case 1: //-- Start
                    strSQL += "9998, 'AR'";
                    break;
                case 2: //-- Error
                    if (m_iRunning == 1)  //-- 이전 상태가 AutoRun
                    {
                        string sSQL1 = "SELECT * FROM ERROR WHERE IDX = " + MmiGV.iErrorCode.ToString();
                        if (SQLiteDB.Select(sSQL1, ref SQLiteDB.ReaderAlarm))
                        {
                            strSQL += MmiGV.iErrorCode.ToString() + ",'ER'";
                        }
                        else
                        {
                            strSQL += "9999, 'ST'";
                        }
                    }
                    else
                    {   //-- Stop이 먼저 발생한후 발생한 에러는 집계하지 않는다.
                        strSQL += "9999, 'ST'";
                    }
                    break;
                default:
                    strSQL += "9999, 'ST'";
                    break;
            }
            strSQL += ", '  ', NOW(), 0, '**')";
            SQLiteDB.Execute(strSQL);

            MmiGV.tmDownTime.SetTime();

            strSQL = "SELECT RSTAT, SDATE FROM TRACKING";
            if (SQLiteDB.Select(strSQL, ref SQLiteDB.ReaderTracking))
            {
                int iRecordCount = SQLiteDB.RecCount("SELECT COUNT(IDX) FROM TRACKING;");
                if (iRecordCount >= MmiGV.iMTBAMaxRec)
                {
                    SQLiteDB.Execute("DELETE FROM TRACKOLD");

                    strSQL = "INSERT INTO TRACKOLD (IDX, RCODE, RSTAT, SDATE, DTIME)";
                    strSQL += "SELECT IDX, RCODE, RSTAT, SDATE, DTIME FROM TRACKING";
                    SQLiteDB.Execute(strSQL);

                    SQLiteDB.ReaderTracking.Read();
                    DateTime dt = DateTime.Parse(SQLiteDB.ReaderTracking["SDATE"].ToString());

                    strSQL = "DELETE FROM TRACKING WHERE";
                    strSQL += " FORMAT(SDATE, 'yyyyMMddHHmmss') < ";
                    strSQL += " " + string.Format("{0:yyyyMMddHHmmss}", dt) + "";
                    SQLiteDB.Execute(strSQL);
                }
            }
        }

        private static void DeviceSelectionRefresh()
        {
            if (MmiGV.frmMain.lblDevice.InvokeRequired)
            {
                MmiGV.frmMain.lblDevice.Invoke(new Action(() => { MmiGV.frmMain.lblDevice.Text = ""; }));
            }
            else
            {
                MmiGV.frmMain.lblDevice.Text = " ";
            }

            string strSQL = "SELECT * FROM DEVICE WHERE IDX =" + MmiGV.iDevNo.ToString();
            if (SQLiteDB.Select(strSQL, ref SQLiteDB.ReaderDeviceData))
            {
                if (SQLiteDB.ReaderDeviceData.Read())
                {
                    string strName = SQLiteDB.ReaderDeviceData["DEVICE_NAME"].ToString();
                    string strDev = $"[{MmiGV.iDevNo:D2}]" + strName;

                    MmiGV.frmMain.lblDevice.Invoke(new Action(() =>
                    {
                        MmiGV.frmMain.lblDevice.Text = strDev;
                    }));
                }
            }
        }

        private static void MachineStatusRefresh()
        {
            CThreadMMILog MMILog = CThreadMMILog.GetInstance;
            Debug.Assert(MMILog != null);

            if (MmiGV.pShMem.GetMachineStatus())
            {
                MmiGV.frmMain.frmAuto1.lblUPH.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmAuto1.lblUPH.Text = $"{MmiGV.pShMem.RMachineStatus.UPH}" ;
                }));    
            }
        }

        private static void ScreenRefresh()
        {
            switch (MmiGV.iScreenNo)
            {
                case (int)eSCR.SCREEN_AUTO1:
                    Auto1Refresh();
                    break;
                case (int)eSCR.SCREEN_AUTO_TRIGGER:
                    ScanTriggerEngineerRefresh();
                    break;
                case (int)eSCR.SCREEN_AUTO_VISION:
                    VisionMotorRefresh();
                    break;
                case (int)eSCR.SCREEN_MANUAL_LIST:
                    break;
                case (int)eSCR.SCREEN_MANUAL_OP:
                    break;
                case (int)eSCR.SCREEN_MOTOR_SETTING:
                    MmiGV.pShMem.GetMotorData(MmiGV.iCurrAxis);
                    MmiGV.pShMem.GetMotorStatus(MmiGV.iCurrAxis);
                    MotorDataRefresh();
                    break;
                case (int)eSCR.SCREEN_DATA:
                    break;
                case (int)eSCR.SCREEN_SYSTEM_PARAM:
                    break;
                case (int)eSCR.SCREEN_USE_SKIP:
                    UseSkipRefresh();
                    break;
                case (int)eSCR.SCREEN_LAMP_BUZZER:
                    break;
                case (int)eSCR.SCREEN_USER_REGIST:
                    break;
                case (int)eSCR.SCREEN_MOTOR_CFG:
                    break;
                case (int)eSCR.SCREEN_IO:
                    if (MmiGV.pShMem.IsGetIO())
                    {
                        IORefresh();
                    }
                    break;
                case (int)eSCR.SCREEN_DM_BIT:
                    DMBitRefresh();
                    break;
                case (int)eSCR.SCREEN_ALARM:
                    break;
            }
        }

        // Reads what the engineer screen shows - SEQ's view of the recipe and
        // the counter channel - and hands it over to be painted. A missed
        // read is a lost round; only a run of them is a lost link.
        private static void ScanTriggerEngineerRefresh()
        {
            FormScanTrigger frm = MmiGV.frmMain.frmScanTrigger;
            if (frm == null || !frm.bWatch) return;
            if (m_swScanTriggerEngineer.ElapsedMilliseconds < ScanTriggerEngineerPeriodMs) return;
            m_swScanTriggerEngineer.Restart();

            bool bDisplay = MmiGV.pShMem.GetScanTriggerDisplay();
            bool bCounter = MmiGV.pShMem.GetScanTriggerCounter();

            // The motor strip and jog card on the same screen.
            frm.RenderMotorStatus(MmiGV.pShMem.GetMotorStatus(frm.nMotorAxis));

            if (bDisplay || bCounter)
            {
                m_iScanTriggerEngineerMiss = 0;
                frm.RenderFromSeq(bDisplay, bCounter);
            }
            else if (++m_iScanTriggerEngineerMiss == ScanTriggerMissLimit)
            {
                frm.LinkLost();
            }
        }

        // The VISION screen carries the same motor strip and jog bar as the
        // TRIGGER screen, so that the stage can be nudged under the camera
        // without leaving the image. Only the axis it is showing is read.
        private static void VisionMotorRefresh()
        {
            // iScreenNo is already 13, so VISION is the screen on show; reading
            // Control.Visible from this thread would be the only cross-thread
            // touch in the function and tells us nothing more.
            FormVision frm = MmiGV.frmMain.frmVision;
            if (frm == null) return;
            if (m_swVisionMotor.ElapsedMilliseconds < VisionMotorPeriodMs) return;
            m_swVisionMotor.Restart();

            frm.motorBar.Render(MmiGV.pShMem.GetMotorStatus(frm.motorBar.Axis));

            // TRIGGER's Scan Trigger card opens from this screen (SCAN SET), and
            // START is pressed here. Follow a scan set or started from here
            // (state, line rate, DONE) the way TRIGGER does;
            // the counter and the hardware cards are not here, so only the
            // display is read.
            FormScanTrigger trig = MmiGV.frmMain.frmScanTrigger;
            if (trig != null && trig.bScanTriggerWatch && MmiGV.pShMem.GetScanTriggerDisplay())
            {
                trig.RenderFromSeq(true, false);
            }
        }

        private static void Auto1Refresh()
        {
            if (MmiGV.dmData.DMValue[1] == 1)
            {   // Start
                MmiGV.frmMain.frmAuto1.swRun.Start();
                MmiGV.frmMain.frmAuto1.swStop.Stop();
            }
            else if (MmiGV.dmData.DMValue[1] == 0)
            {   // Stop
                MmiGV.frmMain.frmAuto1.swRun.Stop();
                MmiGV.frmMain.frmAuto1.swStop.Start();
            }

            MmiGV.frmMain.frmAuto1.lblAir1.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblAir1.Text = $"{MmiGV.pShMem.RMachineStatus.AirPressure1:0.00}";
            }));

            MmiGV.frmMain.frmAuto1.lblAir2.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblAir2.Text = $"{MmiGV.pShMem.RMachineStatus.AirPressure2:0.00}";
            }));

            MmiGV.frmMain.frmAuto1.lblAir3.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblAir3.Text = $"{MmiGV.pShMem.RMachineStatus.AirPressure3:0.00}";
            }));

            MmiGV.frmMain.frmAuto1.lblUPH.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblUPH.Text = MmiGV.pShMem.RMachineStatus.UPH.ToString();
            }));

            if (MmiGV.iTragetUPH > 0 )
            {
                double dRatio = ((double)MmiGV.pShMem.RMachineStatus.UPH / (double)MmiGV.iTragetUPH) * 100;
                MmiGV.frmMain.frmAuto1.lblRate.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmAuto1.lblRate.Text = $"{dRatio:F2} %";
                }));
            }

            MmiGV.frmMain.frmAuto1.lblPanelInCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblPanelInCount.Text = $"{MmiGV.pShMem.RMachineStatus.PanelInCount}";
            }));

            MmiGV.frmMain.frmAuto1.lblInCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblInCount.Text = $"{MmiGV.pShMem.RMachineStatus.UnitInCnt}";
            }));

            MmiGV.frmMain.frmAuto1.lblOutCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblOutCount.Text = $"{MmiGV.pShMem.RMachineStatus.UnitOutCnt}";
            }));

            MmiGV.frmMain.frmAuto1.lblGoodCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblGoodCount.Text = $"{MmiGV.pShMem.RMachineStatus.UnitGoodCnt}";
            }));

            MmiGV.frmMain.frmAuto1.lblReworkCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblReworkCount.Text = $"{MmiGV.pShMem.RMachineStatus.UnitReworkCnt}";
            }));

            MmiGV.frmMain.frmAuto1.lblNGCount.Invoke(new Action(() =>
            {
                MmiGV.frmMain.frmAuto1.lblNGCount.Text = $"{MmiGV.pShMem.RMachineStatus.UnitNGCnt}";
            }));

            MmiGV.pShMem.GetFlip1Map();
            MmiGV.pShMem.GetFlip2Map();
            MmiGV.pShMem.GetPallet1Map();
            MmiGV.pShMem.GetPallet2Map();
            MmiGV.pShMem.GetGoodTray1Map();
            MmiGV.pShMem.GetGoodTray2Map();
            MmiGV.pShMem.GetReworkTrayMap();
            MmiGV.pShMem.GetNGTrayMap();

            MmiGV.pShMem.GetFlip1VisionResult();
            MmiGV.pShMem.GetFlip2VisionResult();
            MmiGV.pShMem.GetPallet1VisionResult();
            MmiGV.pShMem.GetPallet2VisionResult();
            MmiGV.pShMem.GetFrontPickerVisionResult();
            MmiGV.pShMem.GetRearPickerVisionResult();
            MmiGV.pShMem.GetGoodTray1VisionResult();
            MmiGV.pShMem.GetGoodTray2VisionResult();
            MmiGV.pShMem.GetReworkTrayVisionResult();
            MmiGV.pShMem.GetNGTrayVisionResult();

        }

        private static void MotorDataRefresh()
        {
            double[] fPos = new double[2];
            double[] fVel = new double[2];
            double[] fPosCommon = new double[2];
            double[] fVelCommon = new double[2];

            for (int i = 1; i < 50; i++)
            {
                fPos[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uPos[i] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
                fVel[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uVel[i] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
                fPos[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 4]), out fPos[1])) ? fPos[1] : 0.0;
                fVel[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 5]), out fVel[1])) ? fVel[1] : 0.0;

                if ((Math.Abs(fPos[0] - fPos[1]) >= 0.005) ||
                    (Math.Abs(fVel[0] - fVel[1]) >= 1))
                {
                    MmiGV.frmMain.frmMotorSetting.gdMotor.Invoke(new Action(() =>
                    {
                        MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 4] = $"{fPos[0]:F3}";
                        MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 5] = $"{fVel[0]:F0}";
                    }));
                }
            }
            for (int i = 0; i < 50; i++)
            {
                fPosCommon[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uPos[i + 50] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
                fVelCommon[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uVel[i + 50] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
                fPosCommon[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 4]), out fPosCommon[1])) ? fPosCommon[1] : 0.0;
                fVelCommon[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 5]), out fVelCommon[1])) ? fVelCommon[1] : 0.0;


                if ((Math.Abs(fPosCommon[0] - fPosCommon[1]) >= 0.005) ||
                    (Math.Abs(fVelCommon[0] - fVelCommon[1]) >= 1))
                {
                    MmiGV.frmMain.frmMotorSetting.gdMotorCommon.Invoke(new Action(() =>
                    {
                        MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 4] = $"{fPosCommon[0]:F3}";
                        MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 5] = $"{fVelCommon[0]:F0}";
                    }));
                }
            }
            //for (int i = 0; i < 50; i++)
            //{
            //    fPos[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uPos[i] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
            //    fVel[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uVel[i] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
            //    fPos[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 4]), out fPos[1])) ? fPos[1] : 0.0;
            //    fVel[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 5]), out fVel[1])) ? fVel[1] : 0.0;

            //    fPosCommon[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uPos[i + 50] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
            //    fVelCommon[0] = (double)MmiGV.pShMem.RMotorData[MmiGV.iCurrAxis].uVel[i + 50] / (double)MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
            //    fPosCommon[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 4]), out fPosCommon[1])) ? fPosCommon[1] : 0.0;
            //    fVelCommon[1] = (double.TryParse(Convert.ToString(MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 2, 5]), out fVelCommon[1])) ? fVelCommon[1] : 0.0;

            //    if ((Math.Abs(fPos[0] - fPos[1]) >= 0.005) ||
            //        (Math.Abs(fVel[0] - fVel[1]) >= 1))
            //    {
            //        MmiGV.frmMain.frmMotorSetting.gdMotor.Invoke(new Action(() =>
            //        {
            //            MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 4] = $"{fPos[0]:F3}";
            //            MmiGV.frmMain.frmMotorSetting.gdMotor[i + 1, 5] = $"{fVel[0]:F0}";
            //        }));
            //    }

            //    if ((Math.Abs(fPosCommon[0] - fPosCommon[1]) >= 0.005) ||
            //        (Math.Abs(fVelCommon[0] - fVelCommon[1]) >= 1))
            //    {
            //        MmiGV.frmMain.frmMotorSetting.gdMotorCommon.Invoke(new Action(() =>
            //        {
            //            MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 1, 4] = $"{fPosCommon[0]:F3}";
            //            MmiGV.frmMain.frmMotorSetting.gdMotorCommon[i + 1, 5] = $"{fVelCommon[0]:F0}";
            //        }));
            //    }
            //}





            m_iCurrIndex = MmiGV.pShMem.RMTStatus.CurrentIndex;
            if (MmiGV.frmMain.frmMotorSetting.lblCurrentIndex.Text != m_iCurrIndex.ToString())
            {
                MmiGV.frmMain.frmMotorSetting.lblCurrentIndex.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.lblCurrentIndex.Text = m_iCurrIndex.ToString();
                }));
            }

            m_dCurrPos = MmiGV.pShMem.RMTStatus.CurrentPosition/
                         MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;

            if (MmiGV.frmMain.frmMotorSetting.lblCurrentPosition.Text != m_dCurrPos.ToString())
            {
                MmiGV.frmMain.frmMotorSetting.lblCurrentPosition.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.lblCurrentPosition.Text = $"{m_dCurrPos:0.000}";
                }));
            }

            m_iNextIndex = MmiGV.pShMem.RMTStatus.NextIndex;
            if (MmiGV.frmMain.frmMotorSetting.lblNextIndex.Text != m_iNextIndex.ToString())
            {
                MmiGV.frmMain.frmMotorSetting.lblNextIndex.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.lblNextIndex.Text = m_iNextIndex.ToString();
                }));
            }

            m_dNextPos = MmiGV.pShMem.RMTStatus.NextPosition /
                         MmiGV.mtConfigData[MmiGV.iCurrAxis].uPulseRate;
            if (MmiGV.frmMain.frmMotorSetting.lblNextPosition.Text != m_dNextPos.ToString())
            {
                MmiGV.frmMain.frmMotorSetting.lblNextPosition.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.lblNextPosition.Text = $"{m_dNextPos:0.000}";
                }));
            }

            if (MmiGV.pShMem.RMTStatus.HOME)
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_HOME.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_HOME.BackColor = Color.Blue;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_HOME.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_HOME.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.Busy)
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_MOVING.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_MOVING.BackColor = Color.Blue;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_MOVING.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_MOVING.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.CW)
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_CW.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_CW.BackColor = Color.Red;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_CW.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_CW.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.CCW)
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_CCW.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_CCW.BackColor = Color.Red;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_CCW.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_CCW.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.Org)
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_ORG.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_ORG.BackColor = Color.Brown;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btnMTS_ORG.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btnMTS_ORG.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.SVON)
            {
                MmiGV.frmMain.frmMotorSetting.btmMTS_SERVO.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btmMTS_SERVO.BackColor = Color.Blue;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.btmMTS_SERVO.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.btmMTS_SERVO.BackColor = Color.Black;
                }));
            }

            if (MmiGV.pShMem.RMTStatus.ALM)
            {
                MmiGV.frmMain.frmMotorSetting.bntMTS_ALARM.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.bntMTS_ALARM.BackColor = Color.Red;
                }));
            }
            else
            {
                MmiGV.frmMain.frmMotorSetting.bntMTS_ALARM.Invoke(new Action(() =>
                {
                    MmiGV.frmMain.frmMotorSetting.bntMTS_ALARM.BackColor = Color.Black;
                }));
            }
        }
        private static void UseSkipRefresh()
        {
            CUtil Util = CUtil.GetInstance;
            Debug.Assert(Util != null);

            MmiGV.frmMain.frmDataOption.gdOption.Invoke(new Action(() =>
            {
                if (bfUseSkip1 != MmiGV.pShMem.GetDM(16))
                {
                    for (int i = 0; i < MmiGV.frmMain.frmDataOption.gdOption.Rows.Count - 1; i++)
                    {
                        if(Util.BIT(MmiGV.pShMem.GetDM(16), i))
                        {
                            MmiGV.frmMain.frmDataOption.gdOption[i + 2, 2] = "ON";
                        }
                        else
                        {
                            MmiGV.frmMain.frmDataOption.gdOption[i + 2, 2] = "OFF";
                        }
                    }
                    bfUseSkip1 = MmiGV.pShMem.GetDM(16);
                }

                if (bfUseSkip2 != MmiGV.pShMem.GetDM(17))
                {
                    for (int i = 0; i < MmiGV.frmMain.frmDataOption.gdOption.Rows.Count - 1; i++)
                    {
                        if (Util.BIT(MmiGV.pShMem.GetDM(17), i))
                        {
                            MmiGV.frmMain.frmDataOption.gdOption[i + 2, 5] = "ON";
                        }
                        else
                        {
                            MmiGV.frmMain.frmDataOption.gdOption[i + 2, 5] = "OFF";
                        }
                    }
                    bfUseSkip2 = MmiGV.pShMem.GetDM(17);
                }
            }));
        }

        private static void IORefresh()
        {
            MmiGV.frmMain.frmMonitorIO.IORefresh();
        }

        private static void DMBitRefresh()
        {
            MmiGV.frmMain.frmMonitorBitDM.BitRefresh();
            MmiGV.frmMain.frmMonitorBitDM.DMRefresh();

        }
    }
}
