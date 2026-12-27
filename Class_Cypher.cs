using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Forms;
using DarkUI.Forms;


public class Class_Cypher
{
    //################################################################################################################################################
    //################################################################################################################################################
    //################################################################################################################################################
    //THOSES FUNCTIONS WORKS FOR 0x27,0x01 SEED REQUEST

    static byte[] Key1 = new byte[2] { 0x00, 0x90 };
    static byte[] Key2 = new byte[2] { 0x83, 0x04 };
    static byte[] Key3 = new byte[2] { 0x35, 0x84 };

    public static UInt16 ToUInt16BE(byte[] TwoBytes)
    {
        UInt16 k0 = BitConverter.ToUInt16(TwoBytes, 0);
        UInt16 k1 = BitConverter.ToUInt16(BitConverter.GetBytes(k0).Reverse().ToArray(), 0);
        return k1;
    }

    public static void CheckForKeyBytes(string ThisECU)
    {
        if (ThisECU != "")
        {
            string ThisPath = Application.StartupPath + @"\ECUS_KEYS.txt";
            if (File.Exists(ThisPath))
            {
                string[] AllLines = File.ReadAllLines(ThisPath);
                foreach (string ThisLine in AllLines)
                {
                    if (ThisLine.Contains(ThisECU))
                    {
                        string[] SplittedLine = ThisLine.Split('|');
                        byte[] KeysBytes = StringToByteArray(SplittedLine[1]);

                        Key1[0] = KeysBytes[0];
                        Key1[1] = KeysBytes[1];

                        Key2[0] = KeysBytes[2];
                        Key2[1] = KeysBytes[3];

                        Key3[0] = KeysBytes[4];
                        Key3[1] = KeysBytes[5];

                        //GForm_Main.method_1("Firmware keys bytes found!" + Environment.NewLine);
                        return;
                    }
                }
            }
        }
    }

    public static byte[] StringToByteArray(string hex)
    {
        return Enumerable.Range(0, hex.Length)
                         .Where(x => x % 2 == 0)
                         .Select(x => Convert.ToByte(hex.Substring(x, 2), 16))
                         .ToArray();
    }

    public static UInt16 GetKey01(byte[] SeedTwoBytes, string ThisECU)
    {
        CheckForKeyBytes(ThisECU);

        UInt16 s = ToUInt16BE(SeedTwoBytes);
        UInt16 k0 = ToUInt16BE(Key1);
        UInt16 k1 = ToUInt16BE(Key2);
        UInt16 k2 = ToUInt16BE(Key3);

        Int32 sa_key = (((k2 != 0 ? s * k1 % k2 : s * k1) ^ (s + k0)) & 0xFFFF);

        byte[] b = BitConverter.GetBytes(sa_key);
        byte[] FinalKey = new byte[2] { b[0], b[1] };
        return ToUInt16BE(FinalKey);
    }

    // Key for security access 27 41 / 27 42 (memory read).

    private struct Key41Set
    {
        public readonly uint Key1, Rot1, Key2, Rot2, Adder;
        public Key41Set(uint key1, uint rot1, uint key2, uint rot2, uint adder)
        {
            Key1 = key1; Rot1 = rot1; Key2 = key2; Rot2 = rot2; Adder = adder;
        }
    }

    // Key sets by the algorithm byte the ECU sends with its seed, from the ROMs in
    // Honda's rewrite files. Comments list the part-number prefixes that use each set.
    private static readonly Dictionary<byte, Key41Set> Keys41 = new Dictionary<byte, Key41Set>
    {
        { 0x01, new Key41Set(0xAE0D23FF, 2, 0x406558B3, 0, 0x00000000) },   // 37805-RMX, RNA, RNB, RNC, RND, RNE, RNF, RNG, RNH, RNJ, RNL, RNT, RNX, RRA, RRB, RRC, RRD, RRF, RRH
        { 0x03, new Key41Set(0xBA88887B, 2, 0x00000000, 0, 0x38F1EABF) },   // 37805-RSH, RSJ, RSP
        { 0x04, new Key41Set(0x16A4ABB0, 1, 0xBFE85A6D, 0, 0x00000000) },   // 37805-RJE
        { 0x05, new Key41Set(0x41925035, 3, 0x94FE20CB, 1, 0x05546276) },   // 37805-RN0
        { 0x06, new Key41Set(0x84AE1368, 0, 0x00000000, 2, 0x4CA58263) },   // 37805-R8F, RYE
        { 0x07, new Key41Set(0x00000000, 3, 0x7279F20E, 0, 0x8E3E8FAA) },   // 37805-RV0
        { 0x08, new Key41Set(0x6D7532AC, 2, 0x9D623B64, 0, 0x3B7868CF) },   // 37805-REX, REZ, RZA, RZP, RZS, RZT, RZV
        { 0x09, new Key41Set(0xBC90A75C, 3, 0x41B85234, 2, 0x00000000) },   // 37805-RDA, RDB, RJA, RKG
        { 0x0A, new Key41Set(0x00000000, 2, 0xC5F36646, 3, 0x69672ADD) },   // 37805-R0N, RBR
        { 0x0B, new Key41Set(0xFAFECC04, 1, 0xE846FD92, 0, 0x167294BC) },   // 37805-PCX, PZX, RP3
        { 0x0C, new Key41Set(0x00000000, 0, 0x2584E18A, 2, 0xBE463505) },   // 37805-RL5, RL6
        { 0x0D, new Key41Set(0x693CF077, 3, 0x68B758F9, 3, 0x00000000) },   // 37805-RK1, RK2
        { 0x0E, new Key41Set(0x00000000, 0, 0x443BBE2E, 2, 0x69C66F64) },   // 37805-RTW
        { 0x0F, new Key41Set(0x00000000, 2, 0x6AB12711, 0, 0xDE884609) },   // 37805-R37
        { 0x10, new Key41Set(0x00000000, 3, 0xF010F4AE, 0, 0xBE8B19BB) },   // 37805-RBJ, RBK
        { 0x11, new Key41Set(0x00000000, 2, 0x0F182F84, 3, 0x2AF4532B) },   // 37805-R8A
        { 0x13, new Key41Set(0x27AC9F6B, 0, 0x00000000, 1, 0x8B556903) },   // 37805-RB0, RB1, RB2, RB6, RB7, RB9, RC0, RC1, RC8, RD1, RD7, RD8, RD9
        { 0x14, new Key41Set(0x41CEEC74, 2, 0x00000000, 3, 0xA75A47A4) },   // 37805-RE0, RP6, RSL
        { 0x16, new Key41Set(0xABDF4D17, 3, 0xED7F7AA4, 0, 0x00000000) },   // 37805-R8K
        { 0x17, new Key41Set(0x3E3A1BAE, 1, 0x00000000, 0, 0x40D4AA26) },   // 37805-RL8
        { 0x19, new Key41Set(0x00000000, 2, 0x5BC6EC76, 3, 0x56E98BC6) },   // 37805-R70, R71, R72, R74, R75, R76, R77, R78, R84
        { 0x1A, new Key41Set(0x67E976C1, 0, 0x783E1739, 2, 0x00000000) },   // 37805-RL9, RWC
        { 0x1B, new Key41Set(0x42BB4FC8, 3, 0x00000000, 0, 0x2A52E631) },   // 37805-R40, R41, R42, R43, R44, R46, R48, R49
        { 0x1C, new Key41Set(0xA2951C93, 0, 0x74B440E6, 3, 0x00000000) },   // 37805-RME
        { 0x1F, new Key41Set(0x63721CCA, 3, 0x2B773741, 2, 0xB746B250) },   // 37805-RGL, RGM, RGW
        { 0x20, new Key41Set(0x95583E2C, 0, 0xF396B56F, 3, 0x00000000) },   // 37805-RD2, RK8, RK9
        { 0x22, new Key41Set(0x34D47B24, 2, 0xBAF4477A, 1, 0xCDC20BE6) },   // 37806-RYE
        { 0x24, new Key41Set(0x9040753C, 1, 0x284C1451, 0, 0x00000000) },   // 37806-RD2
        { 0x25, new Key41Set(0x00000000, 0, 0x31135FD1, 3, 0xE9096353) },   // 37806-RP6
        { 0x26, new Key41Set(0x00000000, 2, 0x11249380, 3, 0x80DD9B0B) },   // 37806-RBJ, RBK
        { 0x28, new Key41Set(0x642EB0B8, 3, 0x6D933F13, 1, 0x00000000) },   // 37806-RTW
        { 0x29, new Key41Set(0x00000000, 1, 0x0488B33D, 0, 0xEEA21D19) },   // 37806-RN0
        { 0x2A, new Key41Set(0x28F17A60, 3, 0x00000000, 1, 0x9EC4A055) },   // 37806-RKG
        { 0x2E, new Key41Set(0x7E9C33C7, 1, 0x00000000, 0, 0x71EFF29F) },   // 37806-R8K
        { 0x2F, new Key41Set(0xBFE9D9EA, 1, 0x00000000, 0, 0x86F9BF3D) },   // 37806-R8A
        { 0x33, new Key41Set(0x00000000, 0, 0x4EDE9181, 2, 0x06299BE5) },   // 37806-RE0, RSL
        { 0x34, new Key41Set(0xD37EE6A4, 0, 0xF806AF67, 2, 0x95B73E14) },   // 37806-RV0
    };

    /// <summary>Computes the 27 42 key for a seed, or returns 0 if the algorithm is unknown.</summary>
    /// <param name="seed">The 4-byte seed, read big-endian.</param>
    /// <param name="algorithm">The algorithm byte that follows the seed.</param>
    public static uint GetKey41(uint seed, byte algorithm)
    {
        Key41Set k;
        if (!Keys41.TryGetValue(algorithm, out k))
        {
            DarkMessageBox.Show("Unknown algorithm 0x" + algorithm.ToString("X2") + ", no keys available", "Security Issue", MessageBoxButtons.OK, MessageBoxIcon.Hand);
            return 0U;
        }
        return ComputeKey41(seed, k.Key1, k.Rot1, k.Key2, k.Rot2, k.Adder);
    }

    /// <summary>The ECU's own key formula.</summary>
    public static uint ComputeKey41(uint seed, uint key1, uint rot1, uint key2, uint rot2, uint adder)
    {
        uint a = RotateLeft(key1 + seed, rot1);
        uint b = RotateRight(key2 + seed, rot2);
        return (a ^ b ^ (seed & 0xFFFFU) * (seed >> 16)) + adder;
    }

    private static uint RotateLeft(uint x, uint n)
    {
        return n == 0 ? x : x << (int)n | x >> (int)(32 - n);
    }

    private static uint RotateRight(uint x, uint n)
    {
        return n == 0 ? x : x >> (int)n | x << (int)(32 - n);
    }

    public Class_Cypher()
    {
    }
}
