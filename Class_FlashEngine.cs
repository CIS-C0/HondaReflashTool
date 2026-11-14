using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SAE.J2534;

//#####################################################################################################
//.rwd firmware flash for the SH7058 1Mb Keihin ECU (R42-A2x0 family), independent from the UI so it can be
//run against the real ECU (J2534RawTransport) or a simulated ECU (Class_FlashSelfTest).
//
//What was learned on the car (2011 Accord 2.4 MT, 37805-R42-A240, GODIAG J2534 FW 1.14):
// - The GODIAG ISO15765 channel hangs on any multi frame request (8 bytes or more), so ISO-TP is done here in
//   software over a raw CAN channel. Requests 18 DA 10 F1, responces 18 DA F1 10, the ECU pads with 0x55.
// - ECU flow control: 30 00 00 (no block size, no separation time). Request download answer: max block 0x802.
// - Sequence: 10 03, 27 01/02 (2 bytes seed/key), 10 02, 31 01 FF 00 (erase, ~4sec of 7F 31 78),
//   2E F1 01 + 3 firmware keys, 34 00 44 <start> <size>, 36 x496 blocks, 37, 31 01 FF 01.
// - In bootloader (erased ECU) the same sequence works, 22 F1 90 is refused (7F 22 31).
//#####################################################################################################

//CAN frames transport used by the flash engine
public interface IFlashTransport
{
    //Sends one CAN frame (8 data bytes) to the ECU (CAN ID 18 DA <ECU> F1)
    void SendFrame(byte[] Data8);

    //Next CAN frame data from the ECU (CAN ID 18 DA F1 <ECU>), null after TimeoutMs
    byte[] ReadFrame(int TimeoutMs);

    void ClearRx();

    //Battery voltage on OBD pin 16, NaN when it can't be read
    double ReadBatteryVolts();
}

public class J2534RawTransport : IFlashTransport
{
    private readonly Device ThisDevice;
    private readonly Channel ThisChannel;
    private readonly byte EcuByte;

    public J2534RawTransport(Device device, Channel channel, byte ecuByte)
    {
        ThisDevice = device;
        ThisChannel = channel;
        EcuByte = ecuByte;
    }

    public void SendFrame(byte[] Data8)
    {
        byte[] data = new byte[12];
        data[0] = 0x18;
        data[1] = 0xDA;
        data[2] = EcuByte;
        data[3] = 0xF1;
        Array.Copy(Data8, 0, data, 4, Math.Min(8, Data8.Length));
        ThisChannel.SendMessage(new SAE.J2534.Message(data, TxFlag.CAN_29BIT_ID));
    }

    public byte[] ReadFrame(int TimeoutMs)
    {
        DateTime Deadline = DateTime.Now.AddMilliseconds(TimeoutMs);
        do
        {
            int Remaining = (int)(Deadline - DateTime.Now).TotalMilliseconds;
            GetMessageResults results = ThisChannel.GetMessages(1, Math.Max(1, Math.Min(50, Remaining)));
            if (results.Messages == null) continue;
            foreach (SAE.J2534.Message message in results.Messages)
            {
                byte[] d = message.Data;
                if (d == null || d.Length < 5) continue;
                //only frames from the ECU, our own echoes (18 DA <ECU> F1) and other modules are skipped
                if (d[0] != 0x18 || d[1] != 0xDA || d[2] != 0xF1 || d[3] != EcuByte) continue;
                byte[] Frame = new byte[d.Length - 4];
                Array.Copy(d, 4, Frame, 0, Frame.Length);
                return Frame;
            }
        }
        while (DateTime.Now < Deadline);
        return null;
    }

    public void ClearRx()
    {
        ThisChannel.ClearRxBuffer();
    }

    public double ReadBatteryVolts()
    {
        try
        {
            return ThisDevice.MeasureBatteryVoltage() / 1000.0;
        }
        catch
        {
            return double.NaN;
        }
    }
}

public class FlashJob
{
    public string CalID = "";                //key lookup in ECUS_KEYS.txt
    public byte UnlockMode = 0x01;
    public uint Start;
    public uint Size;
    public byte[] FirmwareEncrypted = new byte[0];
    public byte[] FirmwareKeys = new byte[0];  //3 bytes sent with 2E F1 01
    public bool DryRun;                       //stop after the unlock, before the programming session
    public double MinBatteryVolts = 11.5;     //refuse to start (before erasing) below this
}

public class FlashResult
{
    public bool Success;
    public bool EraseStarted;
    public string Step = "";
    public string Message = "";
    public int BlocksSent;
    public int BlocksTotal;
}

public class FlashEngine
{
    public IFlashTransport Transport;
    public byte EcuByte = 0x10;
    public Action<string> Log = delegate { };          //important lines (UI + log files)
    public Action<string> FrameLog = delegate { };     //every CAN frame (log file only)
    public Action<int> Progress = delegate { };        //0-100 during the transfer
    public Action<double> Battery = delegate { };      //every battery reading (NaN when unreadable)
    public Func<byte[], ushort> KeyFunction;           //seed -> key (Class_Cypher.GetKey01), set by the caller

    public bool BadResponse;
    public byte LastNrc;
    private readonly List<byte[]> PendingFrames = new List<byte[]>();

    //UDS negative responce codes (ISO 14229, same list as comma.ai opendbc uds.py)
    public static string NrcName(byte Code)
    {
        switch (Code)
        {
            case 0x10: return "general reject";
            case 0x11: return "service not supported";
            case 0x12: return "sub-function not supported";
            case 0x13: return "incorrect message length or format";
            case 0x14: return "response too long";
            case 0x21: return "busy, repeat request";
            case 0x22: return "conditions not correct";
            case 0x24: return "request sequence error";
            case 0x25: return "no response from subnet component";
            case 0x26: return "failure prevents execution";
            case 0x31: return "request out of range";
            case 0x33: return "security access denied";
            case 0x35: return "invalid key";
            case 0x36: return "exceeded number of attempts (wait before trying again)";
            case 0x37: return "required time delay not expired (wait ~10 min, ignition ON)";
            case 0x70: return "upload/download not accepted";
            case 0x71: return "transfer data suspended";
            case 0x72: return "general programming failure";
            case 0x73: return "wrong block sequence counter";
            case 0x78: return "response pending";
            case 0x7E: return "sub-function not supported in active session";
            case 0x7F: return "service not supported in active session";
            case 0x81: return "RPM too high";
            case 0x82: return "RPM too low";
            case 0x83: return "engine is running (turn the engine off)";
            case 0x84: return "engine is not running";
            case 0x85: return "engine run time too low";
            case 0x86: return "temperature too high";
            case 0x87: return "temperature too low";
            case 0x88: return "vehicle speed too high";
            case 0x89: return "vehicle speed too low";
            case 0x8A: return "throttle/pedal too high";
            case 0x8B: return "throttle/pedal too low";
            case 0x8C: return "transmission not in neutral";
            case 0x8D: return "transmission not in gear";
            case 0x8F: return "brake switch not closed";
            case 0x90: return "shifter not in park";
            case 0x91: return "torque converter clutch locked";
            case 0x92: return "voltage too high";
            case 0x93: return "voltage too low (charge the battery)";
            default: return "unknown";
        }
    }

    public static string Hex(byte[] b)
    {
        if (b == null) return "null";
        StringBuilder sb = new StringBuilder(b.Length * 3);
        for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("X2")).Append(i < b.Length - 1 ? " " : "");
        return sb.ToString();
    }

    private void Send(byte[] Frame)
    {
        FrameLog("TX " + Hex(Frame));
        Transport.SendFrame(Frame);
    }

    private byte[] Read(int TimeoutMs)
    {
        if (PendingFrames.Count > 0)
        {
            byte[] p = PendingFrames[0];
            PendingFrames.RemoveAt(0);
            return p;
        }
        byte[] f = Transport.ReadFrame(TimeoutMs);
        if (f != null) FrameLog("RX " + Hex(f));
        return f;
    }

    //#####################################################################################################
    //ISO-TP (ISO 15765-2) in software
    public bool IsoTpSend(byte[] Payload, bool Verbose)
    {
        int Length = Payload.Length;
        if (Length == 0 || Length > 4095)
        {
            Log("ISO-TP: invalid length " + Length);
            return false;
        }

        if (Length <= 7)
        {
            byte[] SF = new byte[8];
            SF[0] = (byte)Length;
            Array.Copy(Payload, 0, SF, 1, Length);
            Send(SF);
            return true;
        }

        byte[] FF = new byte[8];
        FF[0] = (byte)(0x10 | ((Length >> 8) & 0x0F));
        FF[1] = (byte)(Length & 0xFF);
        Array.Copy(Payload, 0, FF, 2, 6);
        Send(FF);

        int Offset = 6;
        int Sequence = 1;
        while (Offset < Length)
        {
            //flow control: 30 = continue, 31 = wait, 32 = overflow/abort
            int BlockSize = 0;
            int STmin = 0;
            int WaitCount = 0;
            while (true)
            {
                byte[] FC = Read(1000);
                if (FC == null)
                {
                    Log("ISO-TP: no flow control from the ECU (sent " + Offset + "/" + Length + " bytes)");
                    return false;
                }
                if ((FC[0] >> 4) != 3)
                {
                    //example: a negative responce instead of a flow control, kept for the responce reader
                    Log("ISO-TP: ECU sent " + Hex(FC) + " instead of a flow control");
                    PendingFrames.Add(FC);
                    return false;
                }
                int FlowStatus = FC[0] & 0x0F;
                if (FlowStatus == 0)
                {
                    BlockSize = FC.Length > 1 ? FC[1] : 0;
                    STmin = FC.Length > 2 ? FC[2] : 0;
                    if (Verbose) Log("ISO-TP: flow control " + Hex(FC));
                    break;
                }
                if (FlowStatus == 1 && WaitCount < 50)
                {
                    WaitCount++;
                    Log("ISO-TP: ECU asked to wait (" + WaitCount + ")");
                    continue;
                }
                Log("ISO-TP: flow control refused the transfer: " + Hex(FC));
                return false;
            }

            //STmin 0x00-0x7F = ms, 0xF1-0xF9 = 100-900us (use 1ms), other values reserved (use 127ms)
            int DelayMs = 0;
            if (STmin >= 0x01 && STmin <= 0x7F) DelayMs = STmin;
            else if (STmin >= 0xF1 && STmin <= 0xF9) DelayMs = 1;
            else if (STmin != 0) DelayMs = 127;

            int SentInBlock = 0;
            while (Offset < Length && (BlockSize == 0 || SentInBlock < BlockSize))
            {
                byte[] CF = new byte[8];
                CF[0] = (byte)(0x20 | (Sequence & 0x0F));
                int ThisCount = Math.Min(7, Length - Offset);
                Array.Copy(Payload, Offset, CF, 1, ThisCount);
                Send(CF);
                Offset += ThisCount;
                Sequence++;
                SentInBlock++;
                if (DelayMs > 0) Thread.Sleep(DelayMs);
            }
        }
        return true;
    }

    public byte[] IsoTpReceive(DateTime Deadline)
    {
        while (DateTime.Now < Deadline)
        {
            int Remaining = (int)(Deadline - DateTime.Now).TotalMilliseconds;
            byte[] Frame = Read(Math.Max(1, Remaining));
            if (Frame == null) return null;
            if (Frame.Length < 1) continue;
            int FrameType = Frame[0] >> 4;

            if (FrameType == 0)
            {
                int Length = Frame[0] & 0x0F;
                if (Length == 0 || Length > Frame.Length - 1)
                {
                    Log("ISO-TP: ignored invalid single frame " + Hex(Frame));
                    continue;
                }
                byte[] Payload = new byte[Length];
                Array.Copy(Frame, 1, Payload, 0, Length);
                return Payload;
            }

            if (FrameType == 1)
            {
                if (Frame.Length < 2) continue;
                int Length = ((Frame[0] & 0x0F) << 8) | Frame[1];
                if (Length < 8)
                {
                    Log("ISO-TP: ignored invalid first frame " + Hex(Frame));
                    continue;
                }
                byte[] Payload = new byte[Length];
                int Received = Math.Min(6, Frame.Length - 2);
                Array.Copy(Frame, 2, Payload, 0, Received);

                //flow control: continue, no block size, no separation time
                Send(new byte[] { 0x30, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });

                int ExpectedSequence = 1;
                while (Received < Length)
                {
                    byte[] CF = Read(1000);
                    if (CF == null)
                    {
                        Log("ISO-TP: missing consecutive frame (" + Received + "/" + Length + ")");
                        return null;
                    }
                    if (CF.Length < 2 || (CF[0] >> 4) != 2 || (CF[0] & 0x0F) != (ExpectedSequence & 0x0F))
                    {
                        Log("ISO-TP: unexpected frame " + Hex(CF) + " (" + Received + "/" + Length + ")");
                        return null;
                    }
                    int ThisCount = Math.Min(Math.Min(7, CF.Length - 1), Length - Received);
                    Array.Copy(CF, 1, Payload, Received, ThisCount);
                    Received += ThisCount;
                    ExpectedSequence++;
                }
                return Payload;
            }

            Log("ISO-TP: ignored unexpected frame " + Hex(Frame));
        }
        return null;
    }

    //#####################################################################################################
    //UDS request: returns the responce payload (SID first), or null.
    //BadResponse is true for a negative responce (payload returned, NRC in LastNrc) and for no responce (null).
    //NRC 0x21 (busy, repeat request) means the request was not processed: it is sent again, up to 3 times.
    public byte[] Request(byte[] Req, bool Verbose)
    {
        byte[] Resp = null;
        for (int Attempt = 0; Attempt <= 3; Attempt++)
        {
            if (Attempt > 0)
            {
                Log("ECU busy (7F " + Req[0].ToString("X2") + " 21), sending again (" + Attempt + "/3)");
                Thread.Sleep(200);
            }
            Resp = RequestOnce(Req, Verbose);
            if (!(BadResponse && Resp != null && LastNrc == 0x21)) break;
        }
        return Resp;
    }

    private byte[] RequestOnce(byte[] Req, bool Verbose)
    {
        BadResponse = false;
        LastNrc = 0;
        try
        {
            Transport.ClearRx();
            PendingFrames.Clear();
            if (Verbose) Log("Send: " + Hex(Req));
            if (!IsoTpSend(Req, Verbose) && PendingFrames.Count == 0)
            {
                Log("Request " + Hex(Req.Take(Math.Min(4, Req.Length)).ToArray()) + "... not sent");
                BadResponse = true;
                return null;
            }

            byte PositiveSID = (byte)(Req[0] + 0x40);
            DateTime Deadline = DateTime.Now.AddMilliseconds(2000);
            int PendingCount = 0;
            while (DateTime.Now < Deadline)
            {
                byte[] Payload = IsoTpReceive(Deadline);
                if (Payload == null) break;

                if (Payload[0] == 0x7F && Payload.Length >= 3 && Payload[1] == Req[0])
                {
                    if (Payload[2] == 0x78)
                    {
                        //responce pending: the ECU needs more time, up to 10sec after each pending
                        PendingCount++;
                        if (Verbose && (PendingCount == 1 || PendingCount % 10 == 0)) Log("Response pending (" + PendingCount + ")...");
                        Deadline = DateTime.Now.AddMilliseconds(10000);
                        continue;
                    }
                    LastNrc = Payload[2];
                    Log("Received: " + Hex(Payload));
                    Log("BAD Response to " + Payload[1].ToString("X2") + ": 0x" + Payload[2].ToString("X2") + " " + NrcName(Payload[2]));
                    BadResponse = true;
                    return Payload;
                }
                if (Payload[0] == PositiveSID)
                {
                    if (Verbose) Log("Received: " + Hex(Payload));
                    return Payload;
                }
                Log("Ignored unexpected message: " + Hex(Payload));
            }
            Log("Timeout waiting for response to " + Hex(Req.Take(Math.Min(4, Req.Length)).ToArray()) + (Req.Length > 4 ? "..." : ""));
        }
        catch (Exception ex)
        {
            Log("Request error: " + ex.GetType().Name + ": " + ex.Message);
        }
        BadResponse = true;
        return null;
    }

    private bool Fail(FlashResult Result, string Message)
    {
        Result.Message = Message;
        Log("FLASH STOPPED at " + Result.Step + ": " + Message);
        return false;
    }

    private bool Step(FlashResult Result, string StepName, byte[] Req, out byte[] Resp)
    {
        Result.Step = StepName;
        Resp = Request(Req, true);
        if (Resp == null) return Fail(Result, "no responce");
        if (BadResponse) return Fail(Result, "negative responce 0x" + LastNrc.ToString("X2") + " (" + NrcName(LastNrc) + ")");
        //like opendbc uds.py: services with a sub-function must echo it (10 03 -> 50 03, 27 01 -> 67 01, 31 01 -> 71 01)
        if ((Req[0] == 0x10 || Req[0] == 0x27 || Req[0] == 0x31) && Req.Length >= 2 && (Resp.Length < 2 || Resp[1] != Req[1]))
        {
            return Fail(Result, "responce " + Hex(Resp) + " does not echo the sub-function 0x" + Req[1].ToString("X2"));
        }
        return true;
    }

    //#####################################################################################################
    public FlashResult RunFlash(FlashJob Job)
    {
        FlashResult Result = new FlashResult();
        byte[] R;

        //########## checks before sending anything
        Result.Step = "job checks";
        if (Job.UnlockMode != 0x01) { Fail(Result, "unlock mode must be 0x27,0x01 for this ECU"); return Result; }
        if (KeyFunction == null) { Fail(Result, "no key function"); return Result; }
        if (Job.FirmwareKeys == null || Job.FirmwareKeys.Length != 3) { Fail(Result, "firmware keys must be 3 bytes"); return Result; }
        if (Job.FirmwareEncrypted == null || Job.FirmwareEncrypted.Length == 0 || Job.FirmwareEncrypted.Length != Job.Size) { Fail(Result, "firmware length does not match the header size"); return Result; }

        double Volts = Transport.ReadBatteryVolts();
        Battery(Volts);
        Log("Battery: " + (double.IsNaN(Volts) ? "unknown" : Volts.ToString("0.00", CultureInfo.InvariantCulture) + " V"));
        if (double.IsNaN(Volts)) { Fail(Result, "battery voltage can't be read, nothing sent"); return Result; }
        if (Volts < Job.MinBatteryVolts) { Fail(Result, "battery " + Volts.ToString("0.00", CultureInfo.InvariantCulture) + " V is below " + Job.MinBatteryVolts.ToString("0.0", CultureInfo.InvariantCulture) + " V, nothing sent"); return Result; }

        //########## unlock (nothing is changed in the ECU)
        if (!Step(Result, "diagnostic session (10 03)", new byte[] { 0x10, 0x03 }, out R)) return Result;
        if (!Step(Result, "security seed (27 01)", new byte[] { 0x27, 0x01 }, out R)) return Result;
        if (R.Length != 4 || R[1] != 0x01) { Fail(Result, "unexpected seed responce " + Hex(R)); return Result; }
        byte[] Seed = new byte[] { R[2], R[3] };
        if (Seed[0] == 0 && Seed[1] == 0) { Fail(Result, "the ECU returned a zero seed"); return Result; }
        //key bytes order as accepted by the ECU: BitConverter.GetBytes(GetKey01()) = low byte first
        //(car log: seed 10 28 -> 27 02 01 70, seed 70 A3 -> 27 02 8B 93)
        ushort Key = KeyFunction(Seed);
        byte[] KeyBytes = new byte[] { (byte)(Key & 0xFF), (byte)(Key >> 8) };
        Log("Seed " + Hex(Seed) + " -> key " + Hex(KeyBytes));
        if (!Step(Result, "security key (27 02)", new byte[] { 0x27, 0x02, KeyBytes[0], KeyBytes[1] }, out R)) return Result;
        if (R.Length < 2 || R[1] != 0x02) { Fail(Result, "unexpected key responce " + Hex(R)); return Result; }
        Log("Security Authorized: ECU Unlocked");

        if (Job.DryRun)
        {
            Result.Step = "dry run";
            Result.Message = "DRY RUN: unlock OK, stopped before the programming session";
            Log(Result.Message);
            return Result;
        }

        //battery again, last chance to stop before erasing
        Volts = Transport.ReadBatteryVolts();
        Battery(Volts);
        Log("Battery before programming: " + (double.IsNaN(Volts) ? "unknown" : Volts.ToString("0.00", CultureInfo.InvariantCulture) + " V"));
        if (double.IsNaN(Volts) || Volts < Job.MinBatteryVolts) { Result.Step = "battery check"; Fail(Result, "battery too low or unreadable, stopped before erasing"); return Result; }

        //########## programming
        if (!Step(Result, "programming session (10 02)", new byte[] { 0x10, 0x02 }, out R)) return Result;

        //from here the ECU firmware is erased, a failure leaves the ECU in its bootloader (it can be flashed again)
        Result.EraseStarted = true;
        if (!Step(Result, "erase memory (31 01 FF 00)", new byte[] { 0x31, 0x01, 0xFF, 0x00 }, out R)) return Result;
        if (R.Length < 4 || R[1] != 0x01 || R[2] != 0xFF || R[3] != 0x00) { Fail(Result, "unexpected erase responce " + Hex(R)); return Result; }
        Log("Memory erased: " + Hex(R));

        if (!Step(Result, "write firmware keys (2E F1 01)", new byte[] { 0x2E, 0xF1, 0x01, Job.FirmwareKeys[0], Job.FirmwareKeys[1], Job.FirmwareKeys[2] }, out R)) return Result;
        if (R.Length < 3 || R[1] != 0xF1 || R[2] != 0x01) { Fail(Result, "unexpected write data responce " + Hex(R)); return Result; }

        byte[] RequestDownload = new byte[11];
        RequestDownload[0] = 0x34;
        RequestDownload[1] = 0x00;  //data format: no compression/encryption info (the data itself is the encrypted rwd data)
        RequestDownload[2] = 0x44;  //4 bytes size, 4 bytes address
        for (int i = 0; i < 4; i++) RequestDownload[3 + i] = (byte)((Job.Start >> ((3 - i) * 8)) & 0xFF);
        for (int i = 0; i < 4; i++) RequestDownload[7 + i] = (byte)((Job.Size >> ((3 - i) * 8)) & 0xFF);
        if (!Step(Result, "request download (34)", RequestDownload, out R)) return Result;

        //74 LFID MaxBlockLength(n bytes), n = LFID high nibble
        if (R.Length < 3) { Fail(Result, "request download responce too short " + Hex(R)); return Result; }
        int LenBytes = R[1] >> 4;
        if (LenBytes < 1 || LenBytes > 4 || R.Length < 2 + LenBytes) { Fail(Result, "invalid request download responce " + Hex(R)); return Result; }
        int BlockSize = 0;
        for (int i = 0; i < LenBytes; i++) BlockSize = (BlockSize << 8) | R[2 + i];
        if (BlockSize < 3 || BlockSize > 4095) { Fail(Result, "invalid max block length " + BlockSize); return Result; }
        int ChunkSize = BlockSize - 2;
        Result.BlocksTotal = (Job.FirmwareEncrypted.Length + ChunkSize - 1) / ChunkSize;
        Log("Request download OK | max block 0x" + BlockSize.ToString("X") + " | " + Result.BlocksTotal + " blocks");

        //########## transfer
        Result.Step = "transfer data (36)";
        DateTime Started = DateTime.Now;
        int Count = 0;
        for (int Offset = 0; Offset < Job.FirmwareEncrypted.Length; Offset += ChunkSize)
        {
            Count++;
            int ThisChunk = Math.Min(ChunkSize, Job.FirmwareEncrypted.Length - Offset);
            byte Bsc = (byte)(Count & 0xFF);
            byte[] Transfer = new byte[2 + ThisChunk];
            Transfer[0] = 0x36;
            Transfer[1] = Bsc;
            Array.Copy(Job.FirmwareEncrypted, Offset, Transfer, 2, ThisChunk);

            R = Request(Transfer, false);
            if (R == null || BadResponse || R.Length < 2 || R[1] != Bsc)
            {
                Result.Step = "transfer data (36) block " + Count + "/" + Result.BlocksTotal;
                Fail(Result, "data offset 0x" + Offset.ToString("X") + ", " + (R == null ? "no responce" : "responce " + Hex(R)));
                return Result;
            }
            Result.BlocksSent = Count;
            Progress((int)(((long)(Offset + ThisChunk) * 100) / Job.FirmwareEncrypted.Length));

            if (Count % 50 == 0 || Offset + ThisChunk >= Job.FirmwareEncrypted.Length)
            {
                double V = Transport.ReadBatteryVolts();
                Battery(V);
                Log("Block " + Count + "/" + Result.BlocksTotal + " OK | battery " + (double.IsNaN(V) ? "unknown" : V.ToString("0.00", CultureInfo.InvariantCulture) + " V"));
                //a low voltage is only reported, stopping in the middle is worse than finishing
                if (!double.IsNaN(V) && V < Job.MinBatteryVolts - 0.5) Log("WARNING: battery is low during the flash");
            }
        }
        Log("Transfer finished: " + Count + " blocks in " + (DateTime.Now - Started).ToString(@"mm\:ss"));

        //########## finish
        if (!Step(Result, "request transfer exit (37)", new byte[] { 0x37 }, out R)) return Result;
        if (!Step(Result, "check dependencies (31 01 FF 01)", new byte[] { 0x31, 0x01, 0xFF, 0x01 }, out R)) return Result;
        if (R.Length < 4 || R[1] != 0x01 || R[2] != 0xFF || R[3] != 0x01) { Fail(Result, "unexpected check dependencies responce " + Hex(R)); return Result; }
        Log("Check dependencies responce: " + Hex(R));

        Result.Success = true;
        Result.Step = "done";
        Result.Message = "all steps answered positively by the ECU";
        return Result;
    }
}

//#####################################################################################################
//Checks of a .rwd/.rwd.gz firmware file before flashing, without using Class_RWD (its decryption needs the
//part number in the file name and its checksum check always passes).
public class FirmwareCheckResult
{
    public bool Ok;
    public List<string> Errors = new List<string>();
    public List<string> Info = new List<string>();
    public string FilePath = "";
    public string Sha256 = "";
    public string PartNumber = "";
    public byte CanAddress;
    public uint Start;
    public uint Size;
    public byte[] FirmwareKeys = new byte[0];
    public string[] SupportedVersions = new string[0];
    public byte[] Encrypted = new byte[0];
    public byte[] Decrypted = new byte[0];
    public byte InternalChecksum;
    public byte ExpectedInternalChecksum;
    public int DiffCount = -1;
    public List<string> DiffRanges = new List<string>();
}

public static class FirmwareValidator
{
    public const uint SH7058_START = 0x8000;
    public const uint SH7058_SIZE = 0xF8000;
    public const uint SH7058_CHECKSUM_ADDRESS = 0x8400;

    public static byte[] ReadRwdBytes(string FilePath)
    {
        byte[] Raw = File.ReadAllBytes(FilePath);
        if (Raw.Length >= 2 && Raw[0] == 0x1F && Raw[1] == 0x8B)
        {
            using (MemoryStream In = new MemoryStream(Raw))
            using (GZipStream Gz = new GZipStream(In, CompressionMode.Decompress))
            using (MemoryStream Out = new MemoryStream())
            {
                Gz.CopyTo(Out);
                return Out.ToArray();
            }
        }
        return Raw;
    }

    //Keihin SH7058 rwd cipher: decrypted = (((e ^ k2) + k1) - k0) & 0xFF, k0..k2 = firmware keys from the header
    public static byte[] DecoderTable(byte[] Keys)
    {
        byte[] Table = new byte[256];
        for (int e = 0; e < 256; e++) Table[e] = (byte)((((e ^ Keys[2]) + Keys[1]) - Keys[0]) & 0xFF);
        return Table;
    }

    //R42 checksum: the byte at ROM 0x8400 makes the byte sum of the whole firmware area (0x8000-0xFFFFF) equal 0 mod 256.
    //Verified on two stock calibrations (A240 and A220): both sum to 0 exactly (1 chance in 65536 by luck), while the
    //HondaReflashTool algorithm (InternalChecksumTool) needs a different bootloader sum for each (0xB1 and 0x76).
    public static int FirmwareSum256(byte[] Firmware)
    {
        int Sum = 0;
        for (int i = 0; i < Firmware.Length; i++) Sum += Firmware[i];
        return Sum & 0xFF;
    }

    //Checksum byte value that makes FirmwareSum256 equal 0
    public static byte ExpectedChecksum256(byte[] Firmware, int ChecksumOffset)
    {
        int SumOthers = (FirmwareSum256(Firmware) - Firmware[ChecksumOffset]) & 0xFF;
        return (byte)((256 - SumOthers) & 0xFF);
    }

    //HondaReflashTool checksum algorithm (negative byte sum with +255 wrap, plus a bootloader sum), kept for information only
    public static byte InternalChecksumTool(byte[] Firmware, int ChecksumOffset, byte BootloaderSum)
    {
        int Sum = 0;
        for (int i = 0; i < Firmware.Length; i++)
        {
            if (i == ChecksumOffset) continue;
            Sum -= Firmware[i];
            if (Sum < 0) Sum += 255;
        }
        int Value = BootloaderSum + Sum;
        if (Value >= 256) Value -= 255;
        return (byte)Value;
    }

    public static int BootloaderSumFor(string StartupPath, string PartNumber)
    {
        string ThisPath = Path.Combine(StartupPath, "BootLoaderSumBytesList.txt");
        if (!File.Exists(ThisPath)) return -1;
        foreach (string Line in File.ReadAllLines(ThisPath))
        {
            string[] Parts = Line.Split('|');
            if (Parts.Length >= 2 && Parts[0].Trim() == PartNumber)
            {
                int Value;
                if (int.TryParse(Parts[1].Trim(), out Value) && Value >= 0 && Value <= 255) return Value;
            }
        }
        return -1;
    }

    //Same matching as Class_Cypher.CheckForKeyBytes (first line containing the ECU name), so the check covers
    //the keys that GetKey01 will really use. Returns the 6 hex chars line part or "" when missing.
    public static string SecurityKeysFor(string StartupPath, string CalID)
    {
        string ThisPath = Path.Combine(StartupPath, "ECUS_KEYS.txt");
        if (CalID == "" || !File.Exists(ThisPath)) return "";
        foreach (string Line in File.ReadAllLines(ThisPath))
        {
            if (Line.Contains(CalID))
            {
                string[] Parts = Line.Split('|');
                if (Parts.Length >= 2 && Parts[1].Trim().Length == 12) return Parts[1].Trim();
                return "";
            }
        }
        return "";
    }

    private static uint U32BE(byte[] d, int i)
    {
        return ((uint)d[i] << 24) | ((uint)d[i + 1] << 16) | ((uint)d[i + 2] << 8) | d[i + 3];
    }

    public static FirmwareCheckResult Check(string FilePath, string ExpectedCalID, string StartupPath, string StockReferencePath, byte EcuByte)
    {
        FirmwareCheckResult R = new FirmwareCheckResult();
        R.FilePath = FilePath;
        try
        {
            using (SHA256 Sha = SHA256.Create())
            {
                R.Sha256 = BitConverter.ToString(Sha.ComputeHash(File.ReadAllBytes(FilePath))).Replace("-", "");
            }
            R.Info.Add("File: " + FilePath);
            R.Info.Add("SHA256: " + R.Sha256);

            byte[] Data = ReadRwdBytes(FilePath);
            if (Data.Length < 16 || Data[0] != 0x5A || Data[1] != 0x0D || Data[2] != 0x0A)
            {
                R.Errors.Add("not a 0x5A rwd file (wrong header)");
                return R;
            }

            //header: 6 groups of (count, then count x (length, bytes))
            List<byte[]>[] Headers = new List<byte[]>[6];
            int Idx = 3;
            for (int h = 0; h < 6; h++)
            {
                Headers[h] = new List<byte[]>();
                if (Idx >= Data.Length) { R.Errors.Add("header truncated"); return R; }
                int Count = Data[Idx++];
                for (int c = 0; c < Count; c++)
                {
                    if (Idx >= Data.Length) { R.Errors.Add("header truncated"); return R; }
                    int Len = Data[Idx++];
                    if (Idx + Len > Data.Length) { R.Errors.Add("header truncated"); return R; }
                    byte[] V = new byte[Len];
                    Array.Copy(Data, Idx, V, 0, Len);
                    Idx += Len;
                    Headers[h].Add(V);
                }
            }
            if (Idx + 8 + 4 > Data.Length) { R.Errors.Add("file too short for start/size/checksum"); return R; }
            R.Start = U32BE(Data, Idx);
            R.Size = U32BE(Data, Idx + 4);
            int DataStart = Idx + 8;
            int DataLength = Data.Length - 4 - DataStart;

            //file checksum: byte sum of everything before the last 4 bytes, stored little endian
            ulong FileSum = 0;
            for (int i = 0; i < Data.Length - 4; i++) FileSum += Data[i];
            uint FileSum32 = (uint)(FileSum & 0xFFFFFFFF);
            uint Stored = (uint)Data[Data.Length - 4] | ((uint)Data[Data.Length - 3] << 8) | ((uint)Data[Data.Length - 2] << 16) | ((uint)Data[Data.Length - 1] << 24);
            if (FileSum32 != Stored) R.Errors.Add("rwd file checksum is wrong (computed 0x" + FileSum32.ToString("X8") + ", stored 0x" + Stored.ToString("X8") + ")");
            else R.Info.Add("rwd file checksum OK (0x" + Stored.ToString("X8") + ")");

            //CAN address, versions, firmware keys
            byte[] H2 = Headers[2].SelectMany(x => x).ToArray();
            byte[] H3 = Headers[3].SelectMany(x => x).ToArray();
            byte[] H4 = Headers[4].SelectMany(x => x).ToArray();
            byte[] H5 = Headers[5].SelectMany(x => x).ToArray();
            if (H2.Length < 1) { R.Errors.Add("missing CAN address in header"); return R; }
            R.CanAddress = H2[0];
            if (R.CanAddress != EcuByte) R.Errors.Add("file is for CAN address 0x" + R.CanAddress.ToString("X2") + ", ECU is 0x" + EcuByte.ToString("X2"));
            if (H3.Length == 0 || H3.Length % 16 != 0) R.Errors.Add("invalid supported versions list");
            if (H3.Length / 16 != H4.Length / 6) R.Errors.Add("versions and security keys count differ");
            List<string> Versions = new List<string>();
            for (int i = 0; i + 16 <= H3.Length; i += 16) Versions.Add(Encoding.ASCII.GetString(H3, i, 16).TrimEnd('\0', ' ', '.'));
            R.SupportedVersions = Versions.ToArray();
            R.Info.Add("Supported versions: " + string.Join(", ", R.SupportedVersions));
            if (H5.Length != 3) { R.Errors.Add("firmware keys must be 3 bytes (found " + H5.Length + ")"); return R; }
            R.FirmwareKeys = H5;

            //platform: SH7058 1Mb firmware area
            R.Info.Add("Start 0x" + R.Start.ToString("X") + " | size 0x" + R.Size.ToString("X") + " | data 0x" + DataLength.ToString("X"));
            if (R.Start != SH7058_START || R.Size != SH7058_SIZE) R.Errors.Add("start/size is not the SH7058 1Mb firmware area (0x8000/0xF8000)");
            if (DataLength != R.Size) { R.Errors.Add("data length 0x" + DataLength.ToString("X") + " does not match header size 0x" + R.Size.ToString("X")); return R; }
            R.Encrypted = new byte[DataLength];
            Array.Copy(Data, DataStart, R.Encrypted, 0, DataLength);

            //decrypt, the table must be a 1 to 1 mapping
            byte[] Table = DecoderTable(R.FirmwareKeys);
            if (Table.Distinct().Count() != 256) { R.Errors.Add("cipher table is not 1 to 1"); return R; }
            R.Decrypted = new byte[DataLength];
            for (int i = 0; i < DataLength; i++) R.Decrypted[i] = Table[R.Encrypted[i]];

            //part number inside the decrypted firmware, same search as the ROM editor (37805-, not a Z)
            List<string> Found = new List<string>();
            for (int i = 0; i + 14 <= R.Decrypted.Length; i++)
            {
                if (R.Decrypted[i] == '3' && R.Decrypted[i + 1] == '7' && R.Decrypted[i + 2] == '8' && R.Decrypted[i + 3] == '0' && R.Decrypted[i + 4] == '5' && R.Decrypted[i + 5] == '-' && R.Decrypted[i + 10] != 'Z')
                {
                    Found.Add(Encoding.ASCII.GetString(R.Decrypted, i, 14));
                }
            }
            if (Found.Count != 1) { R.Errors.Add("expected 1 part number in the firmware, found " + Found.Count + " (" + string.Join(", ", Found) + "): wrong cipher or corrupted file"); return R; }
            R.PartNumber = Found[0];
            R.Info.Add("Part number in firmware: " + R.PartNumber);
            if (!R.SupportedVersions.Contains(R.PartNumber)) R.Errors.Add("part number " + R.PartNumber + " is not in the file supported versions");
            if (ExpectedCalID != "" && !R.SupportedVersions.Contains(ExpectedCalID)) R.Errors.Add("ECU calibration " + ExpectedCalID + " is not in the file supported versions");

            //internal checksum (ROM 0x8400): byte sum of the firmware area must be 0 mod 256
            int ChecksumOffset = (int)(SH7058_CHECKSUM_ADDRESS - R.Start);
            R.InternalChecksum = R.Decrypted[ChecksumOffset];
            R.ExpectedInternalChecksum = ExpectedChecksum256(R.Decrypted, ChecksumOffset);
            if (FirmwareSum256(R.Decrypted) != 0) R.Errors.Add("internal checksum at 0x8400 is 0x" + R.InternalChecksum.ToString("X2") + ", expected 0x" + R.ExpectedInternalChecksum.ToString("X2") + " (firmware byte sum must be 0 mod 256): the ECU would reject this firmware");
            else R.Info.Add("Internal checksum OK at 0x8400 (0x" + R.InternalChecksum.ToString("X2") + ", firmware byte sum = 0 mod 256)");

            //HondaReflashTool algorithm, for information (its ROM editor uses it, it is NOT the ECU algorithm)
            int BootSum = BootloaderSumFor(StartupPath, R.PartNumber);
            if (BootSum >= 0)
            {
                byte ToolChecksum = InternalChecksumTool(R.Decrypted, ChecksumOffset, (byte)BootSum);
                if (ToolChecksum != R.InternalChecksum) R.Info.Add("Note: HondaReflashTool checksum algorithm would give 0x" + ToolChecksum.ToString("X2") + " (it is wrong for this ECU, do not use its 'fix checksum')");
            }

            //unlock keys
            string KeyCalID = ExpectedCalID != "" ? ExpectedCalID : R.PartNumber;
            string SecKeys = SecurityKeysFor(StartupPath, KeyCalID);
            if (SecKeys == "") R.Errors.Add("no security keys for " + KeyCalID + " in ECUS_KEYS.txt (the unlock would use wrong keys)");
            else R.Info.Add("Security keys for " + KeyCalID + ": " + SecKeys);

            //differences with the stock firmware, when a reference is given
            if (StockReferencePath != "" && File.Exists(StockReferencePath))
            {
                FirmwareCheckResult Ref = Check(StockReferencePath, "", StartupPath, "", EcuByte);
                if (!Ref.Ok || Ref.Decrypted.Length != R.Decrypted.Length)
                {
                    R.Info.Add("Stock reference " + Path.GetFileName(StockReferencePath) + " could not be used: " + string.Join("; ", Ref.Errors));
                }
                else
                {
                    R.DiffCount = 0;
                    int RangeStart = -1;
                    for (int i = 0; i <= R.Decrypted.Length; i++)
                    {
                        bool Diff = i < R.Decrypted.Length && R.Decrypted[i] != Ref.Decrypted[i];
                        if (Diff) R.DiffCount++;
                        if (Diff && RangeStart < 0) RangeStart = i;
                        if (!Diff && RangeStart >= 0)
                        {
                            if (R.DiffRanges.Count < 50) R.DiffRanges.Add("0x" + (RangeStart + R.Start).ToString("X5") + (i - 1 > RangeStart ? "-0x" + (i - 1 + R.Start).ToString("X5") : ""));
                            RangeStart = -1;
                        }
                    }
                    R.Info.Add("Differences with stock " + Path.GetFileName(StockReferencePath) + ": " + R.DiffCount + " bytes" + (R.DiffRanges.Count > 0 ? " at " + string.Join(", ", R.DiffRanges) : ""));
                }
            }
            else
            {
                R.Info.Add("No stock reference file, differences not checked");
            }
        }
        catch (Exception ex)
        {
            R.Errors.Add("error reading the file: " + ex.GetType().Name + ": " + ex.Message);
        }
        R.Ok = R.Errors.Count == 0;
        return R;
    }
}
