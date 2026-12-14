using System;

namespace MMI
{
    public enum eKeyboardMode
    {
        SOFTWARE = 0,   // the on-screen keyboard opens when a text box is touched
        HARDWARE = 1,   // a keyboard is attached; nothing pops up
    }

    // The settings the System Data screen owns.
    //
    // They live in MachineConfig.ini so they can also be read and changed in
    // the file. A key that is missing is written with its default the first
    // time it is read, so a new machine shows every setting in the file after
    // its first start. Values out of range are pulled back into range.
    static class CSystemConfig
    {
        public const string IniFile = "MachineConfig.ini";

        private const string SectionSystem  = "SYSTEM";
        private const string SectionMachine = "MACHINE";
        private const string SectionVision  = "VISION";

        public const int LogKeepDaysMin = 1;
        public const int LogKeepDaysMax = 3650;
        public const int LifeTimeWarnPercentMin = 50;
        public const int LifeTimeWarnPercentMax = 99;

        public static readonly string[] Languages = { "EN", "KO", "ZH", "VI" };

        public static string MachineName = "MMI";

        // Log files last written more than this many days ago are deleted,
        // MMI and SEQ logs alike.
        public static int LogKeepDays = 90;

        // Folders the log purge walks, separated by ';'. A relative folder is
        // taken from the MMI working folder. MMI writes under LOG there, SEQ
        // under C:\WORK\LOG.
        public static string LogFolders = @"LOG;C:\WORK\LOG";

        // A life time item at or past this share of its limit shows as a
        // warning; at or past the limit it shows as over.
        public static int LifeTimeWarnPercent = 90;

        public static eKeyboardMode Keyboard = eKeyboardMode.SOFTWARE;

        // The language the program starts in: EN, KO, ZH or VI.
        public static string Language = "EN";

        // Auto > VISION scan link (the line scan camera taking the lines of a
        // TRIGGER scan). Kept by the VISION screen, read and written here.
        //
        // VisionWiring says where the trigger pulses go: A into a Coaxlink I/O
        // input, the grabber passing a line trigger to the camera over
        // CoaXPress; B straight into the camera. The camera's own trigger
        // setting matches the wiring and is set up beforehand, not by the MMI.
        //
        // VisionFeaturesA / B are the grabber (Device module) features each
        // wiring needs, "Feature=Value" separated by ';', applied in order when
        // the link comes on and put back when it goes off. The defaults fit the
        // Coaxlink with the trigger on input IIN11; a different input or a
        // different firmware is changed here, in the file.
        public static string VisionWiring = "B";
        public static string VisionFeaturesA =
            "CameraControlMethod=RC;LineInputToolSelector=LIN1;LineInputToolSource=IIN11;" +
            "LineInputToolActivation=RisingEdge;CycleTriggerSource=LIN1";
        public static string VisionFeaturesB = "CameraControlMethod=NC";
        public static bool VisionScanLink = false;

        // VISION live mode: what a GRAB / SNAP of its own sets for its length,
        // and puts back when it ends. The camera waits for an external line
        // trigger for a scan, so without these a live image gets no lines. The
        // camera (remote device) first: free run by default. The grabber
        // (Device module) part is empty by default; wiring A may need its
        // cycle trigger made internal, e.g. CycleTriggerSource=Immediate.
        // Both empty turns live mode off.
        public static string VisionLiveCameraFeatures = "TriggerMode=Off";
        public static string VisionLiveGrabberFeatures = "";

        // Camera internal trigger (method A), for comparing against the
        // external line trigger. The camera runs on its own line rate - the
        // one SEQ works out for the recipe, speed / pitch - instead of taking
        // a line per pulse, and the grabber starts keeping lines on the first
        // trigger pulse of the block, which comes in on a Coaxlink input
        // (wiring A: IIN11, External I/O pins 3 / 12). The grabber then closes
        // the scan after ScanLength lines, as it always does.
        //
        //   INTERNAL TRIGGER          1 = this mode, 0 = external (default)
        //   INTERNAL CAMERA FEATURES  camera (remote device), free run
        //   INTERNAL LINE RATE FEATURE  the camera's line rate, in Hz
        //   INTERNAL GRABBER FEATURES grabber: send the camera no triggers
        //                             (NC) and start the scan on LIN1
        //
        // All of it is set for one scan and put back when the scan ends.
        public static bool VisionInternalTrigger = false;
        public static string VisionInternalCameraFeatures = "TriggerMode=Off";
        public static string VisionInternalLineRateFeature = "AcquisitionLineRate";
        public static string VisionInternalGrabberFeatures =
            "CameraControlMethod=NC;LineInputToolSelector=LIN1;LineInputToolSource=IIN11;" +
            "LineInputToolActivation=RisingEdge;StartOfScanTriggerSource=LIN1";

        public static void SaveInternalTrigger()
        {
            CIniHelper ini = new CIniHelper(IniFile);
            ini.WriteInteger("INTERNAL TRIGGER", VisionInternalTrigger ? 1 : 0, SectionVision);
        }

        // Scan lead-in, mm. A TDI camera's first lines after the triggers
        // start carry what its stages gathered while it stood waiting (the
        // first 256 lines came out saturated, the next ~260 fading), not the
        // object. SET moves the trigger start (motor index 51) this much
        // earlier, and VISION cuts the lines this distance makes off the top of
        // the image, so the image starts at the trigger start typed on the
        // panel. Machine side, like the camera it answers for; 0 turns it off.
        public static double VisionScanLeadInMm = 0.5;
        public const double VisionScanLeadInMaxMm = 50.0;

        // How much earlier than the panel's value motor index 51 actually is,
        // as the last SET wrote it. Kept apart from VisionScanLeadInMm because
        // the panel shows index 51 plus this, and a table written before the
        // lead-in existed (or with another lead-in) must not be shifted by a
        // value it was never written with. Only SET changes it.
        public static double VisionScanLeadInAppliedMm = 0.0;

        public static void SaveScanLeadIn()
        {
            CIniHelper ini = new CIniHelper(IniFile);
            ini.WriteString("SCAN LEAD IN MM", VisionScanLeadInMm.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), SectionVision);
            ini.WriteString("SCAN LEAD IN APPLIED MM", VisionScanLeadInAppliedMm.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), SectionVision);
        }

        public static void Load()
        {
            CIniHelper ini = new CIniHelper(IniFile);

            MachineName = ReadString(ini, SectionMachine, "NAME", MachineName);

            LogKeepDays = Clamp(ReadInteger(ini, SectionSystem, "LOG KEEP DAYS", LogKeepDays),
                                LogKeepDaysMin, LogKeepDaysMax);
            LogFolders = ReadString(ini, SectionSystem, "LOG FOLDERS", LogFolders);
            LifeTimeWarnPercent = Clamp(ReadInteger(ini, SectionSystem, "LIFE TIME WARN PERCENT", LifeTimeWarnPercent),
                                        LifeTimeWarnPercentMin, LifeTimeWarnPercentMax);

            string strKeyboard = ReadString(ini, SectionSystem, "KEYBOARD", Keyboard.ToString());
            eKeyboardMode mode;
            Keyboard = Enum.TryParse(strKeyboard.Trim(), true, out mode) ? mode : eKeyboardMode.SOFTWARE;

            Language = NormalizeLanguage(ReadString(ini, SectionSystem, "LANGUAGE", Language));

            VisionWiring = ReadString(ini, SectionVision, "WIRING", VisionWiring).Trim().ToUpperInvariant() == "A" ? "A" : "B";
            VisionFeaturesA = ReadString(ini, SectionVision, "GRABBER FEATURES A", VisionFeaturesA);
            VisionFeaturesB = ReadString(ini, SectionVision, "GRABBER FEATURES B", VisionFeaturesB);
            VisionScanLink = ReadInteger(ini, SectionVision, "SCAN LINK", VisionScanLink ? 1 : 0) != 0;
            VisionLiveCameraFeatures = ReadString(ini, SectionVision, "LIVE CAMERA FEATURES", VisionLiveCameraFeatures);
            VisionLiveGrabberFeatures = ReadString(ini, SectionVision, "LIVE GRABBER FEATURES", VisionLiveGrabberFeatures);
            VisionInternalTrigger = ReadInteger(ini, SectionVision, "INTERNAL TRIGGER", VisionInternalTrigger ? 1 : 0) != 0;
            VisionInternalCameraFeatures = ReadString(ini, SectionVision, "INTERNAL CAMERA FEATURES", VisionInternalCameraFeatures);
            VisionInternalLineRateFeature = ReadString(ini, SectionVision, "INTERNAL LINE RATE FEATURE", VisionInternalLineRateFeature).Trim();
            VisionInternalGrabberFeatures = ReadString(ini, SectionVision, "INTERNAL GRABBER FEATURES", VisionInternalGrabberFeatures);
            double dLead;
            if (double.TryParse(ReadString(ini, SectionVision, "SCAN LEAD IN MM",
                                           VisionScanLeadInMm.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)),
                                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dLead)
                && dLead >= 0.0 && dLead <= VisionScanLeadInMaxMm)
            {
                VisionScanLeadInMm = dLead;
            }
            if (double.TryParse(ReadString(ini, SectionVision, "SCAN LEAD IN APPLIED MM", "0.000"),
                                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dLead)
                && dLead >= 0.0 && dLead <= VisionScanLeadInMaxMm)
            {
                VisionScanLeadInAppliedMm = dLead;
            }
        }

        public static void SaveVision()
        {
            CIniHelper ini = new CIniHelper(IniFile);

            ini.WriteString("WIRING", VisionWiring, SectionVision);
            ini.WriteInteger("SCAN LINK", VisionScanLink ? 1 : 0, SectionVision);
        }

        // "A=1;B=2" as ordered pairs; blanks and entries without '=' are skipped.
        public static System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> ParseFeatures(string s)
        {
            var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
            foreach (string part in (s ?? "").Split(';'))
            {
                int i = part.IndexOf('=');
                if (i <= 0) continue;
                string k = part.Substring(0, i).Trim(), v = part.Substring(i + 1).Trim();
                if (k.Length > 0) list.Add(new System.Collections.Generic.KeyValuePair<string, string>(k, v));
            }
            return list;
        }

        public static void Save()
        {
            CIniHelper ini = new CIniHelper(IniFile);

            ini.WriteString("NAME", MachineName, SectionMachine);
            ini.WriteInteger("LOG KEEP DAYS", LogKeepDays, SectionSystem);
            ini.WriteString("LOG FOLDERS", LogFolders, SectionSystem);
            ini.WriteInteger("LIFE TIME WARN PERCENT", LifeTimeWarnPercent, SectionSystem);
            ini.WriteString("KEYBOARD", Keyboard.ToString(), SectionSystem);
            ini.WriteString("LANGUAGE", Language, SectionSystem);
        }

        public static string NormalizeLanguage(string strLanguage)
        {
            string strCode = (strLanguage ?? "").Trim().ToUpperInvariant();
            return Array.IndexOf(Languages, strCode) >= 0 ? strCode : Languages[0];
        }

        public static int Clamp(int nValue, int nMin, int nMax)
        {
            return Math.Max(nMin, Math.Min(nMax, nValue));
        }

        private static string ReadString(CIniHelper ini, string strSection, string strKey, string strDefault)
        {
            if (!ini.KeyExists(strKey, strSection))
            {
                ini.WriteString(strKey, strDefault, strSection);
                return strDefault;
            }
            return ini.ReadString(strKey, strSection);
        }

        private static int ReadInteger(CIniHelper ini, string strSection, string strKey, int nDefault)
        {
            if (!ini.KeyExists(strKey, strSection))
            {
                ini.WriteInteger(strKey, nDefault, strSection);
                return nDefault;
            }
            int nValue;
            return int.TryParse(ini.ReadString(strKey, strSection).Trim(), out nValue) ? nValue : nDefault;
        }
    }
}
