using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

//#####################################################################################################
//Simulated R42 ECU (application + bootloader behavior seen on the car) for testing FlashEngine without a car.
//It answers like the real ECU (padding 0x55, flow control 30 00 00, max block 0x802, erase with 7F 31 78)
//and refuses requests sent out of order with 7F <SID> 24 (request sequence error).
//#####################################################################################################
public class SimulatedEcu : IFlashTransport
{
    public double Volts = 12.40;
    public byte[] Seed = new byte[] { 0x10, 0x28 };       //real pair from the car log
    public byte[] ExpectedKey = new byte[] { 0x01, 0x70 };
    public int MaxBlock = 0x802;

    //faults
    public Dictionary<byte, byte> NrcFor = new Dictionary<byte, byte>();       //SID -> NRC
    public HashSet<byte> SilentFor = new HashSet<byte>();                      //SID -> no answer
    public Dictionary<byte, int> PendingFor = new Dictionary<byte, int>();     //SID -> number of 7F xx 78 first
    public int DropResponseAtBlock = -1;
    public int WrongCounterAtBlock = -1;
    public int NrcAtBlock = -1;
    public int FcWaitFrames = 0;
    public byte FcOverflowForSid = 0;
    public int BlockSizeBS = 0;
    public int STmin = 0;
    public bool Noise = false;
    public byte NrcOnCheckDependencies = 0;
    public Dictionary<byte, int> BusyFor = new Dictionary<byte, int>();        //SID -> number of 7F xx 21 (request not processed)
    public bool WrongSessionEcho = false;                                     //answers 50 01 to 10 03

    //what the ECU received
    public List<byte[]> Requests = new List<byte[]>();
    public List<byte> Written = new List<byte>();
    public int FramesReceived = 0;
    public bool TransferExited = false;
    public bool DependenciesChecked = false;

    private readonly Queue<byte[]> Out = new Queue<byte[]>();
    private List<byte> RxBuffer = null;
    private int RxLength = 0;
    private int RxSequence = 0;
    private int CFSinceFC = 0;
    private List<byte[]> PendingCF = null;

    private byte Session = 1;
    private bool SeedSent = false;
    private bool Unlocked = false;
    private bool Erased = false;
    private bool KeysWritten = false;
    private bool Downloading = false;
    private int ExpectedCounter = 1;
    private int BlockNumber = 0;
    private uint DownloadSize = 0;

    private static byte[] Pad(byte[] b)
    {
        byte[] f = new byte[8];
        for (int i = 0; i < 8; i++) f[i] = i < b.Length ? b[i] : (byte)0x55;
        return f;
    }

    private void Respond(params byte[] Payload)
    {
        if (Noise) Out.Enqueue(Pad(new byte[] { 0x03, 0x7E, 0x00, 0x00 }));  //unrelated tester present responce
        if (Payload.Length <= 7)
        {
            byte[] sf = new byte[1 + Payload.Length];
            sf[0] = (byte)Payload.Length;
            Array.Copy(Payload, 0, sf, 1, Payload.Length);
            Out.Enqueue(Pad(sf));
            return;
        }
        byte[] ff = new byte[8];
        ff[0] = (byte)(0x10 | (Payload.Length >> 8));
        ff[1] = (byte)(Payload.Length & 0xFF);
        Array.Copy(Payload, 0, ff, 2, 6);
        Out.Enqueue(ff);
        PendingCF = new List<byte[]>();
        int Offset = 6;
        int Seq = 1;
        while (Offset < Payload.Length)
        {
            int n = Math.Min(7, Payload.Length - Offset);
            byte[] cf = new byte[1 + n];
            cf[0] = (byte)(0x20 | (Seq & 0x0F));
            Array.Copy(Payload, Offset, cf, 1, n);
            PendingCF.Add(Pad(cf));
            Offset += n;
            Seq++;
        }
    }

    private void Nrc(byte Sid, byte Code)
    {
        Respond(0x7F, Sid, Code);
    }

    private void SendFlowControl()
    {
        for (int i = 0; i < FcWaitFrames; i++) Out.Enqueue(Pad(new byte[] { 0x31, 0x00, 0x00 }));
        Out.Enqueue(Pad(new byte[] { 0x30, (byte)BlockSizeBS, (byte)STmin }));
        CFSinceFC = 0;
    }

    public void SendFrame(byte[] Data8)
    {
        FramesReceived++;
        int Type = Data8[0] >> 4;
        if (Type == 0)
        {
            int Len = Data8[0] & 0x0F;
            Handle(Data8.Skip(1).Take(Len).ToArray());
        }
        else if (Type == 1)
        {
            RxLength = ((Data8[0] & 0x0F) << 8) | Data8[1];
            RxBuffer = new List<byte>(Data8.Skip(2).Take(6));
            RxSequence = 1;
            if (FcOverflowForSid != 0 && Data8[2] == FcOverflowForSid)
            {
                Out.Enqueue(Pad(new byte[] { 0x32, 0x00, 0x00 }));
                RxBuffer = null;
                return;
            }
            SendFlowControl();
        }
        else if (Type == 2)
        {
            if (RxBuffer == null) return;
            if ((Data8[0] & 0x0F) != (RxSequence & 0x0F)) { RxBuffer = null; return; }  //real ECU drops the message
            RxSequence++;
            RxBuffer.AddRange(Data8.Skip(1).Take(Math.Min(7, RxLength - RxBuffer.Count)));
            CFSinceFC++;
            if (RxBuffer.Count >= RxLength)
            {
                byte[] Req = RxBuffer.ToArray();
                RxBuffer = null;
                Handle(Req);
            }
            else if (BlockSizeBS > 0 && CFSinceFC >= BlockSizeBS)
            {
                SendFlowControl();
            }
        }
        else if (Type == 3)
        {
            //tester flow control for our multi frame responce
            if (PendingCF != null)
            {
                foreach (byte[] cf in PendingCF) Out.Enqueue(cf);
                PendingCF = null;
            }
        }
    }

    private void Handle(byte[] Req)
    {
        Requests.Add(Req);
        byte Sid = Req[0];
        if (BusyFor.ContainsKey(Sid) && BusyFor[Sid] > 0)
        {
            //busy: the request is not processed at all
            BusyFor[Sid]--;
            Nrc(Sid, 0x21);
            return;
        }
        if (SilentFor.Contains(Sid)) return;
        if (NrcFor.ContainsKey(Sid)) { Nrc(Sid, NrcFor[Sid]); return; }
        if (PendingFor.ContainsKey(Sid)) for (int i = 0; i < PendingFor[Sid]; i++) Nrc(Sid, 0x78);

        switch (Sid)
        {
            case 0x10:
                if (Req.Length != 2) { Nrc(Sid, 0x13); return; }
                if (Req[1] == 0x02 && !Unlocked) { Nrc(Sid, 0x33); return; }
                Session = Req[1];
                if (Req[1] == 0x02) Nrc(Sid, 0x78);
                Respond(0x50, WrongSessionEcho ? (byte)0x01 : Req[1]);
                return;
            case 0x27:
                if (Session != 0x03 && Session != 0x02) { Nrc(Sid, 0x7F); return; }
                if (Req.Length == 2 && Req[1] == 0x01) { SeedSent = true; Respond(0x67, 0x01, Seed[0], Seed[1]); return; }
                if (Req.Length == 4 && Req[1] == 0x02)
                {
                    if (!SeedSent) { Nrc(Sid, 0x24); return; }
                    if (Req[2] != ExpectedKey[0] || Req[3] != ExpectedKey[1]) { Nrc(Sid, 0x35); return; }
                    Unlocked = true;
                    Respond(0x67, 0x02);
                    return;
                }
                Nrc(Sid, 0x13);
                return;
            case 0x31:
                if (Req.Length == 4 && Req[1] == 0x01 && Req[2] == 0xFF && Req[3] == 0x00)
                {
                    if (Session != 0x02 || !Unlocked) { Nrc(Sid, 0x24); return; }
                    for (int i = 0; i < 2; i++) Nrc(Sid, 0x78);
                    Erased = true;
                    Respond(0x71, 0x01, 0xFF, 0x00);
                    return;
                }
                if (Req.Length == 4 && Req[1] == 0x01 && Req[2] == 0xFF && Req[3] == 0x01)
                {
                    if (!TransferExited) { Nrc(Sid, 0x24); return; }
                    if (NrcOnCheckDependencies != 0) { Nrc(Sid, NrcOnCheckDependencies); return; }
                    DependenciesChecked = true;
                    Nrc(Sid, 0x78);
                    Respond(0x71, 0x01, 0xFF, 0x01);
                    return;
                }
                Nrc(Sid, 0x31);
                return;
            case 0x2E:
                if (!Erased || Req.Length != 6 || Req[1] != 0xF1 || Req[2] != 0x01) { Nrc(Sid, 0x24); return; }
                KeysWritten = true;
                Respond(0x6E, 0xF1, 0x01);
                return;
            case 0x34:
                if (!KeysWritten || Req.Length != 11 || Req[2] != 0x44) { Nrc(Sid, 0x24); return; }
                DownloadSize = ((uint)Req[7] << 24) | ((uint)Req[8] << 16) | ((uint)Req[9] << 8) | Req[10];
                Downloading = true;
                ExpectedCounter = 1;
                BlockNumber = 0;
                Respond(0x74, 0x20, (byte)(MaxBlock >> 8), (byte)(MaxBlock & 0xFF));
                return;
            case 0x36:
                if (!Downloading) { Nrc(Sid, 0x24); return; }
                BlockNumber++;
                if (Req.Length < 3 || Req.Length > MaxBlock) { Nrc(Sid, 0x13); return; }
                if (Req[1] != (byte)(ExpectedCounter & 0xFF)) { Nrc(Sid, 0x73); return; }
                if (BlockNumber == NrcAtBlock) { Nrc(Sid, 0x72); return; }
                Written.AddRange(Req.Skip(2));
                ExpectedCounter++;
                if (BlockNumber == DropResponseAtBlock) return;
                if (BlockNumber == WrongCounterAtBlock) { Respond(0x76, (byte)(Req[1] + 1)); return; }
                Respond(0x76, Req[1]);
                return;
            case 0x37:
                if (!Downloading || Written.Count != DownloadSize) { Nrc(Sid, 0x24); return; }
                Downloading = false;
                TransferExited = true;
                Respond(0x77);
                return;
            case 0x22:
                if (Req.Length >= 3 && Req[1] == 0xF1 && Req[2] == 0x81)
                {
                    List<byte> r = new List<byte> { 0x62, 0xF1, 0x81 };
                    r.AddRange(Encoding.ASCII.GetBytes("37805-R42-A240"));
                    r.Add(0x00);
                    r.Add(0x00);
                    Respond(r.ToArray());
                    return;
                }
                Nrc(Sid, 0x31);
                return;
            default:
                Nrc(Sid, 0x11);
                return;
        }
    }

    public byte[] ReadFrame(int TimeoutMs)
    {
        if (Out.Count > 0) return Out.Dequeue();
        Thread.Sleep(Math.Max(1, Math.Min(TimeoutMs, 2)));
        return null;
    }

    public void ClearRx()
    {
        //the real adapter only clears frames already received, our queue holds frames "not yet received"
    }

    public double ReadBatteryVolts()
    {
        return Volts;
    }
}

public static class Class_FlashSelfTest
{
    private static StringBuilder Report;
    private static int Failures;
    private static int Passes;

    private static void Line(string s)
    {
        Report.AppendLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s);
    }

    private static void Expect(string Name, bool Condition, string Detail)
    {
        if (Condition) Passes++;
        else Failures++;
        Line((Condition ? "PASS " : "FAIL ") + Name + (Detail != "" ? " | " + Detail : ""));
    }

    private static FlashEngine NewEngine(SimulatedEcu Ecu, List<string> Logs)
    {
        FlashEngine Engine = new FlashEngine();
        Engine.Transport = Ecu;
        Engine.EcuByte = 0x10;
        Engine.Log = delegate (string s) { Logs.Add(s); };
        Engine.FrameLog = delegate (string s) { };
        Engine.KeyFunction = delegate (byte[] seed) { return Class_Cypher.GetKey01(seed, "37805-R42-A240"); };
        return Engine;
    }

    private static FlashJob SmallJob(int Size)
    {
        FlashJob Job = new FlashJob();
        Job.CalID = "37805-R42-A240";
        Job.Start = 0x8000;
        Job.Size = (uint)Size;
        Job.FirmwareEncrypted = new byte[Size];
        Random Rnd = new Random(1234);
        Rnd.NextBytes(Job.FirmwareEncrypted);
        Job.FirmwareKeys = new byte[] { 0x2A, 0x6C, 0xD7 };
        return Job;
    }

    private static FlashResult RunSim(string Name, SimulatedEcu Ecu, FlashJob Job, List<string> Logs)
    {
        FlashEngine Engine = NewEngine(Ecu, Logs);
        FlashResult R = Engine.RunFlash(Job);
        Line("     " + Name + ": success=" + R.Success + " erase=" + R.EraseStarted + " step='" + R.Step + "' msg='" + R.Message + "' blocks=" + R.BlocksSent + "/" + R.BlocksTotal + " frames=" + Ecu.FramesReceived);
        return R;
    }

    private static bool SameBytes(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    public static int RunAll(string StartupPath, string StockRwd, string StockBin, string V1Rwd, string V1Bin, string LogPath)
    {
        Report = new StringBuilder();
        Failures = 0;
        Passes = 0;
        Line("Flash self test, startup path " + StartupPath);

        try
        {
            //########## 1. key function and byte order against the pairs accepted by the real ECU
            string[,] Pairs = { { "70A3", "8B93" }, { "7CBE", "B186" }, { "D1B4", "3EC8" }, { "8D56", "F30E" }, { "1028", "0170" } };
            for (int i = 0; i < Pairs.GetLength(0); i++)
            {
                byte[] Seed = Class_Cypher.StringToByteArray(Pairs[i, 0]);
                ushort Key = Class_Cypher.GetKey01(Seed, "37805-R42-A240");
                string Sent = (Key & 0xFF).ToString("X2") + (Key >> 8).ToString("X2");
                Expect("key for seed " + Pairs[i, 0], Sent == Pairs[i, 1], "sent " + Sent + ", car accepted " + Pairs[i, 1]);
            }

            //########## 2. own decryption against the tool decrypted files
            FirmwareCheckResult Stock = FirmwareValidator.Check(StockRwd, "37805-R42-A240", StartupPath, "", 0x10);
            Expect("stock rwd valid", Stock.Ok, string.Join("; ", Stock.Errors));
            Expect("stock decrypt == stock bin", Stock.Decrypted.Length > 0 && SameBytes(Stock.Decrypted, File.ReadAllBytes(StockBin)), "");
            FirmwareCheckResult V1 = FirmwareValidator.Check(V1Rwd, "37805-R42-A240", StartupPath, StockRwd, 0x10);
            Expect("v1 rwd valid", V1.Ok, string.Join("; ", V1.Errors));
            Expect("v1 decrypt == v1 bin", V1.Decrypted.Length > 0 && SameBytes(V1.Decrypted, File.ReadAllBytes(V1Bin)), "");
            Expect("v1 differs from stock by 2 bytes (0x8400, 0xB2C3)", V1.DiffCount == 2 && V1.DiffRanges.Count == 2 && V1.DiffRanges[0] == "0x08400" && V1.DiffRanges[1] == "0x0B2C3", V1.DiffCount + " " + string.Join(",", V1.DiffRanges));
            foreach (string s in V1.Info) Line("     " + s);

            //########## 2b. checksum algorithm: firmware byte sum = 0 mod 256 on every stock calibration available
            string A220 = Path.Combine(Path.GetDirectoryName(StockRwd), "37805-R42-A220-M1.rwd.gz");
            if (File.Exists(A220))
            {
                FirmwareCheckResult R220 = FirmwareValidator.Check(A220, "37805-R42-A220", StartupPath, "", 0x10);
                Expect("stock A220 valid (sum 0 mod 256)", R220.Ok && FirmwareValidator.FirmwareSum256(R220.Decrypted) == 0, string.Join("; ", R220.Errors));
            }
            else
            {
                Line("     (A220 not found, skipped)");
            }
            Expect("stock A240 firmware sum = 0 mod 256", FirmwareValidator.FirmwareSum256(Stock.Decrypted) == 0, "");
            Expect("v1 firmware sum = 0 mod 256", FirmwareValidator.FirmwareSum256(V1.Decrypted) == 0, "");

            //a large change (+200 with wrap) fixed with ExpectedChecksum256 gives a valid firmware
            byte[] Big = (byte[])V1.Decrypted.Clone();
            Big[0x3000] = (byte)(Big[0x3000] + 200);
            Big[0x400] = FirmwareValidator.ExpectedChecksum256(Big, 0x400);
            Expect("fixed checksum after a large change -> sum 0", FirmwareValidator.FirmwareSum256(Big) == 0, "chk 0x" + Big[0x400].ToString("X2"));

            //the editor checksum code (Class_Checksums) must give the same byte on a 1Mb padded buffer
            byte[] Padded = new byte[0x100000];
            for (int i = 0; i < 0x8000; i++) Padded[i] = 0xFF;
            Array.Copy(Big, 0, Padded, 0x8000, Big.Length);
            byte Wanted = Padded[0x8400];
            Padded[0x8400] = 0x00;
            byte[] FirmwarePart = new byte[0xF8000];
            Array.Copy(Padded, 0x8000, FirmwarePart, 0, FirmwarePart.Length);
            Expect("editor algorithm == ExpectedChecksum256", FirmwareValidator.ExpectedChecksum256(FirmwarePart, 0x400) == Wanted, "");

            //########## 3. validator refuses broken files
            string TmpDir = Path.Combine(Path.GetTempPath(), "flash_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TmpDir);
            byte[] V1Raw = FirmwareValidator.ReadRwdBytes(V1Rwd);
            int Hdr = V1Raw.Length - 4 - (int)FirmwareValidator.SH7058_SIZE;

            byte[] BadInternal = (byte[])V1Raw.Clone();
            BadInternal[Hdr + 0x5000] ^= 0x01;
            FixFileChecksum(BadInternal);
            FirmwareCheckResult RBad = CheckBytes(TmpDir, "bad_internal.rwd", BadInternal, StartupPath);
            Expect("refuse wrong internal checksum", !RBad.Ok && RBad.Errors.Any(x => x.Contains("internal checksum")), string.Join("; ", RBad.Errors));

            byte[] BadFile = (byte[])V1Raw.Clone();
            BadFile[BadFile.Length - 1] ^= 0x01;
            FirmwareCheckResult RFile = CheckBytes(TmpDir, "bad_file.rwd", BadFile, StartupPath);
            Expect("refuse wrong file checksum", !RFile.Ok && RFile.Errors.Any(x => x.Contains("file checksum")), string.Join("; ", RFile.Errors));

            byte[] Short = V1Raw.Take(V1Raw.Length - 100).ToArray();
            FirmwareCheckResult RShort = CheckBytes(TmpDir, "short.rwd", Short, StartupPath);
            Expect("refuse truncated file", !RShort.Ok, string.Join("; ", RShort.Errors));

            byte[] BadMagic = (byte[])V1Raw.Clone();
            BadMagic[0] = 0x31;
            FirmwareCheckResult RMagic = CheckBytes(TmpDir, "magic.rwd", BadMagic, StartupPath);
            Expect("refuse wrong header", !RMagic.Ok, string.Join("; ", RMagic.Errors));

            FirmwareCheckResult ROther = FirmwareValidator.Check(V1Rwd, "37805-XXX-A000", StartupPath, "", 0x10);
            Expect("refuse other ECU calibration", !ROther.Ok, string.Join("; ", ROther.Errors));

            FirmwareCheckResult RAddr = FirmwareValidator.Check(V1Rwd, "37805-R42-A240", StartupPath, "", 0x11);
            Expect("refuse other CAN address (AT ECU)", !RAddr.Ok, string.Join("; ", RAddr.Errors));
            try { Directory.Delete(TmpDir, true); } catch { }

            //########## 4. simulated flashes
            List<string> L = new List<string>();
            SimulatedEcu E = new SimulatedEcu();
            FlashJob Full = new FlashJob();
            Full.CalID = "37805-R42-A240";
            Full.Start = V1.Start;
            Full.Size = V1.Size;
            Full.FirmwareEncrypted = V1.Encrypted;
            Full.FirmwareKeys = V1.FirmwareKeys;
            FlashResult R = RunSim("full v1 flash", E, Full, L);
            Expect("full flash success", R.Success && E.TransferExited && E.DependenciesChecked && R.BlocksTotal == 496, "");
            Expect("full flash data == firmware", SameBytes(E.Written.ToArray(), Full.FirmwareEncrypted), "written " + E.Written.Count);

            FlashJob Job;
            E = new SimulatedEcu(); E.NrcFor[0x10] = 0x22; L.Clear();
            R = RunSim("NRC on 10 03", E, SmallJob(0x4000), L);
            Expect("NRC on 10 03 -> stop, not erased", !R.Success && !R.EraseStarted, "");

            E = new SimulatedEcu(); E.ExpectedKey = new byte[] { 0x70, 0x01 }; L.Clear();
            R = RunSim("wrong key", E, SmallJob(0x4000), L);
            Expect("wrong key -> stop, not erased", !R.Success && !R.EraseStarted && R.Step.StartsWith("security key"), "");

            E = new SimulatedEcu(); E.Seed = new byte[] { 0, 0 }; L.Clear();
            R = RunSim("zero seed", E, SmallJob(0x4000), L);
            Expect("zero seed -> stop, not erased", !R.Success && !R.EraseStarted, "");

            E = new SimulatedEcu(); E.Volts = 11.2; L.Clear();
            R = RunSim("low battery", E, SmallJob(0x4000), L);
            Expect("low battery -> nothing sent", !R.Success && !R.EraseStarted && E.FramesReceived == 0, "");

            E = new SimulatedEcu(); E.Volts = double.NaN; L.Clear();
            R = RunSim("battery unreadable", E, SmallJob(0x4000), L);
            Expect("battery unreadable -> nothing sent", !R.Success && E.FramesReceived == 0, "");

            E = new SimulatedEcu(); L.Clear();
            Job = SmallJob(0x4000); Job.DryRun = true;
            R = RunSim("dry run", E, Job, L);
            Expect("dry run -> unlock only, no 10 02", !R.Success && !R.EraseStarted && !E.Requests.Any(x => x[0] == 0x10 && x[1] == 0x02) && R.Message.StartsWith("DRY RUN"), "");

            E = new SimulatedEcu(); L.Clear();
            Job = SmallJob(0x4000); Job.UnlockMode = 0x03;
            R = RunSim("unlock mode 03", E, Job, L);
            Expect("unlock mode not 01 -> nothing sent", !R.Success && E.FramesReceived == 0, "");

            E = new SimulatedEcu(); L.Clear();
            Job = SmallJob(0x4000); Job.Size = 0x5000;
            R = RunSim("size mismatch", E, Job, L);
            Expect("size mismatch -> nothing sent", !R.Success && E.FramesReceived == 0, "");

            E = new SimulatedEcu(); E.NrcFor[0x31] = 0x22; L.Clear();
            R = RunSim("NRC on erase", E, SmallJob(0x4000), L);
            Expect("NRC on erase -> stop, erase flagged", !R.Success && R.EraseStarted && R.Step.StartsWith("erase"), "");

            E = new SimulatedEcu(); E.PendingFor[0x31] = 6; L.Clear();
            R = RunSim("erase pending x8", E, SmallJob(0x4000), L);
            Expect("many 78 pending on erase -> success", R.Success, "");

            E = new SimulatedEcu(); E.SilentFor.Add(0x34); L.Clear();
            R = RunSim("no answer to 34", E, SmallJob(0x4000), L);
            Expect("no answer to 34 -> stop at request download", !R.Success && R.EraseStarted && R.Step.StartsWith("request download"), "");

            E = new SimulatedEcu(); E.FcOverflowForSid = 0x34; L.Clear();
            R = RunSim("flow control overflow on 34", E, SmallJob(0x4000), L);
            Expect("flow control overflow -> stop", !R.Success && R.Step.StartsWith("request download"), "");

            E = new SimulatedEcu(); E.FcWaitFrames = 3; L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("flow control wait x3", E, Job, L);
            Expect("flow control wait -> success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.BlockSizeBS = 8; L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("block size 8", E, Job, L);
            Expect("block size 8 -> success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.STmin = 1; L.Clear();
            Job = SmallJob(0x1000);
            R = RunSim("STmin 1ms", E, Job, L);
            Expect("STmin 1ms -> success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.MaxBlock = 0x7FE; L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("block 0x7FE (last block shorter)", E, Job, L);
            Expect("last block shorter -> success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.DropResponseAtBlock = 3; L.Clear();
            R = RunSim("no answer block 3", E, SmallJob(0x4000), L);
            Expect("no answer block 3 -> stop at block 3", !R.Success && R.EraseStarted && R.Step.Contains("block 3/"), "");

            E = new SimulatedEcu(); E.WrongCounterAtBlock = 3; L.Clear();
            R = RunSim("wrong counter block 3", E, SmallJob(0x4000), L);
            Expect("wrong counter in answer -> stop at block 3", !R.Success && R.Step.Contains("block 3/"), "");

            E = new SimulatedEcu(); E.NrcAtBlock = 3; L.Clear();
            R = RunSim("NRC block 3", E, SmallJob(0x4000), L);
            Expect("NRC block 3 -> stop at block 3", !R.Success && R.Step.Contains("block 3/"), "");

            E = new SimulatedEcu(); E.Noise = true; L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("unrelated frames", E, Job, L);
            Expect("unrelated frames ignored -> success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.SilentFor.Add(0x37); L.Clear();
            R = RunSim("no answer to 37", E, SmallJob(0x4000), L);
            Expect("no answer to 37 -> stop", !R.Success && R.Step.StartsWith("request transfer exit"), "");

            E = new SimulatedEcu(); E.NrcOnCheckDependencies = 0x22; L.Clear();
            R = RunSim("NRC on check dependencies", E, SmallJob(0x4000), L);
            Expect("NRC on check dependencies -> stop", !R.Success && R.EraseStarted && R.Step.StartsWith("check dependencies"), "");

            E = new SimulatedEcu(); E.BusyFor[0x34] = 2; E.BusyFor[0x36] = 1; L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("busy (21) on 34 x2 and on a 36 block", E, Job, L);
            Expect("busy 0x21 -> request sent again, success, data OK", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            E = new SimulatedEcu(); E.BusyFor[0x10] = 5; L.Clear();
            R = RunSim("busy (21) x5 on 10 03", E, SmallJob(0x4000), L);
            Expect("busy more than 3 times -> stop, not erased", !R.Success && !R.EraseStarted && R.Message.Contains("busy"), "");

            E = new SimulatedEcu(); E.WrongSessionEcho = true; L.Clear();
            R = RunSim("wrong session echo", E, SmallJob(0x4000), L);
            Expect("50 01 answer to 10 03 -> stop, not erased", !R.Success && !R.EraseStarted && R.Message.Contains("sub-function"), "");

            E = new SimulatedEcu(); E.NrcFor[0x10] = 0x83; L.Clear();
            R = RunSim("engine running NRC", E, SmallJob(0x4000), L);
            Expect("NRC 0x83 explained", !R.Success && R.Message.Contains("engine is running"), R.Message);

            E = new SimulatedEcu(); L.Clear();
            Job = SmallJob(0x4000);
            R = RunSim("baseline small flash", E, Job, L);
            Expect("baseline small flash success", R.Success && SameBytes(E.Written.ToArray(), Job.FirmwareEncrypted), "");

            FlashEngine Eng;

            //multi frame responce reading (22 F1 81, 19 bytes)
            E = new SimulatedEcu(); L.Clear();
            Eng = NewEngine(E, L);
            byte[] P = Eng.Request(new byte[] { 0x22, 0xF1, 0x81 }, true);
            Expect("multi frame responce reassembled", P != null && Encoding.ASCII.GetString(P, 3, 14) == "37805-R42-A240", FlashEngine.Hex(P));

            //multi frame request (9 bytes) like on the car
            E = new SimulatedEcu(); L.Clear();
            Eng = NewEngine(E, L);
            P = Eng.Request(new byte[] { 0x22, 0xF1, 0x81, 0xF1, 0x90, 0xF1, 0x8C, 0xF1, 0x87 }, true);
            Expect("multi frame request sent and answered", P != null && E.Requests.Count == 1 && E.Requests[0].Length == 9, FlashEngine.Hex(P));
        }
        catch (Exception ex)
        {
            Failures++;
            Line("FAIL exception: " + ex);
        }

        Line("RESULT: " + Passes + " passed, " + Failures + " failed");
        File.WriteAllText(LogPath, Report.ToString());
        return Failures;
    }

    private static void FixFileChecksum(byte[] Data)
    {
        ulong Sum = 0;
        for (int i = 0; i < Data.Length - 4; i++) Sum += Data[i];
        uint S = (uint)(Sum & 0xFFFFFFFF);
        Data[Data.Length - 4] = (byte)(S & 0xFF);
        Data[Data.Length - 3] = (byte)((S >> 8) & 0xFF);
        Data[Data.Length - 2] = (byte)((S >> 16) & 0xFF);
        Data[Data.Length - 1] = (byte)((S >> 24) & 0xFF);
    }

    private static FirmwareCheckResult CheckBytes(string Dir, string Name, byte[] Data, string StartupPath)
    {
        string ThisPath = Path.Combine(Dir, Name);
        File.WriteAllBytes(ThisPath, Data);
        return FirmwareValidator.Check(ThisPath, "37805-R42-A240", StartupPath, "", 0x10);
    }
}
