# HondaReflashTool (SH7058 / 37805-R42 edition)

> [!CAUTION]
> ## DISCLAIMER: USE AT YOUR OWN RISK, THE AUTHOR IS NOT RESPONSIBLE
> **This modified tool is shared for educational and research purposes only. The author accepts NO responsibility and
> NO liability for any damage, loss, injury, fine or legal consequence resulting from its use.** Reflashing an ECU can
> brick it and damage the vehicle; modifying a vehicle can be illegal where you live. Everything is provided "AS IS",
> with no warranty of any kind. Tested on one ECU (37805-R42-A240) and one adapter only. Not affiliated with Honda.
>
> **By using this tool you accept the full [DISCLAIMER](DISCLAIMER.md). If you do not accept it, do not use it.**

Open-source CAN bus J2534 reflash tool for Honda/Acura ECUs, based on
[bouletmarc/HondaReflashTool](https://github.com/bouletmarc/HondaReflashTool), with the fixes needed to flash a
2011 Honda Accord ECU **37805-R42-A240** (Renesas SH7058, 1 MB, Keihin) reliably with a low-cost **GODIAG J2534**
adapter.

The full project behind it (method with an AI agent, ECU knowledge base, firmware files, logs):
[CIS-C0/accord-k24z3-ecu-tuning](https://github.com/CIS-C0/accord-k24z3-ecu-tuning).

## What this version changes

| Area | Change |
|---|---|
| Transport | Flashing uses **software ISO-TP over a raw CAN channel** (`Class_FlashEngine.cs`). The GODIAG ISO 15765 channel hangs on multi-frame requests, which can leave an ECU erased. |
| Checksum | 1 MB SH7058: the byte at ROM 0x8400 makes 0x8000-0xFFFFF sum to **0 mod 256** (`Class_Checksums.cs`). The previous mod-255 rule was wrong for this ECU. |
| File checks | `FirmwareValidator`: rwd header and file checksum, start 0x8000 / size 0xF8000, CAN address, exactly one part number, supported versions, security key entry present. |
| Safety | Dry run (unlock only) while `FLASH_DRYRUN.txt` is next to the exe; battery voltage checked (refuses below 11.5 V); confirmation dialogs default to **No**; pin 12 programming voltage off unless `FLASH_PIN12.txt` exists. |
| Logs | Every CAN frame of each flash in `flash_logs\flash_<date>.log`. |
| Self test | Simulated ECU replaying the full UDS sequence, 52 checks: `FlashToolTest.exe --selftest <stock.gz> <stock.bin> <custom.rwd> <custom.bin> <log>` (exit code = failures). |
| Other | VIN read with a multi-frame request; checksum fixed before saving in the editor; startup purchase pop-up removed. |

Details: [FORK_NOTES.md](FORK_NOTES.md).

## Build

> [!WARNING]
> No prebuilt binary is included. Build from source: an exe from the upstream releases does **not** contain these
> changes.

No Visual Studio needed (.NET Framework 4.5):

```
MSBuild.exe FlashToolTest.csproj /t:Rebuild /p:Configuration=Debug /p:OutputPath=..\build\ /p:CscToolPath=<roslyn>\tasks\net472 /p:CscToolExe=csc.exe
```

MSBuild from the .NET Framework 4 folder, Roslyn from its compiler NuGet package. If the build folder lacks them, copy
`ECUS_KEYS.txt`, `Definitions/` and the other support files (from the repo root and `bin/Debug`) next to the built exe. Run the self test before anything else.

## Flash procedure used (37805-R42-A240)

1. Battery on a charger, everything electrical off, laptop on AC power, HDS and any other J2534 program closed.
2. Connect ECU: check the VIN and calibration ID.
3. Send a multi-frame request (e.g. `22 F1 90 F1 81 F1 8C F1 87`) and check it is answered.
4. Dry run with `FLASH_DRYRUN.txt` present: unlock must succeed, nothing is erased.
5. Remove `FLASH_DRYRUN.txt`, flash the `.rwd` (about 3 minutes), ignition off 10 s, start, read DTCs in all modules.

Keep the verified stock `.rwd.gz` of your ECU ready: the same unlock and download sequence works on an erased ECU
(bootloader), which is how a failed flash was recovered.

## How firmware files work

- **Unlock 0x27,0x01** (most 2007+ Honda/Acura): writes a firmware update file (`.rwd` / `.rwd.gz`), not a full `.bin`,
  and cannot read the ROM.
- **Unlock 0x27,0x41** (only the ECUs listed below): can also read the ROM and write a full `.bin`.
- `.rwd` files are partial, encrypted ROM images without the bootloader. The tool decrypts a `.rwd` (0x5A format) to
  a `.bin`, and builds a new `.rwd` from a modified `.bin`, which can then be flashed with unlock 0x27,0x01.
- Firmware update files come with Honda's HDS "J2534 Rewrite" software, or from
  [bouletmarc/HondaCalibFiles](https://github.com/bouletmarc/HondaCalibFiles). Use only the file that matches your
  ECU part number exactly.

## Features (from upstream)

| Status | Feature |
|---|---|
| Done | Read ECU ROM (unlock 0x27,0x41 ECUs only) |
| Done | Write ECU binary (`.bin`) |
| Done | Write ECU firmware (`.rwd`) |
| Done | Checksum for 1 MB `.bin` (SH7058; mod-256 rule in this version) |
| Done | Checksum for 2 MB `.bin` (SH72531 / MPC5554) and 4 MB `.bin` (MED17.9.3 / TC179X) |
| Not done | Checksum for 512 KB (SH7055), 1.5 MB (SH7059), 3 MB (MPC5556) |
| Done | Seed/key unlock 0x27,0x01 |
| Partial | Seed/key unlock 0x27,0x41 (listed ECUs only) |
| Not done | Seed/key unlock 0x27,0x03 and 0x27,0x05 |
| Done | `.rwd` to `.bin` and `.bin` to `.rwd` for 0x5A files (0x31 files: not done) |
| Done | Extract definitions and `.bin` files from FPM |
| Done | OBD2 scan tools, ROM table editor with definitions |
| Not done | Immobilizer tool |

## Adapters

| Adapter | Status |
|---|---|
| GODIAG J2534 (FW 1.14) | **Tested** with this version. Its ISO 15765 channel hangs on multi-frame requests; this version flashes over raw CAN instead. Replug the USB if it stops answering. |
| Others (GNA600, Mongoose, Tactrix OpenPort 2.0...) | Reported to work with the upstream tool; **not tested** with this version. |

## Unlock 0x27,0x41 ECUs (from upstream)

| Car | Years | Algorithm | Key 1 | Key 2 |
|---|---|---|---|---|
| Honda Civic (all?) | 2006-2010 | 0x01 | AE 0D 23 FF | 40 65 58 B3 |
| Honda Ridgeline | 2006-2013 | 0x04 | 16 A4 AB B0 | BF E8 5A 6D |
| Honda CR-V | 2007-2010 | 0x08 | 6D 75 32 AC | 9D 62 3B 64 |
| Acura RDX (in progress) | 2007-2012 | 0x1A | 67 E9 76 C1 | 78 3E 17 39 |
| Honda Freed (in progress) | 2011-2013 | 0x20 | 95 58 3E 2C | F3 96 B5 6F |

The key bytes can be found in the ECU ROM.

## Level 0x41 keys from Honda's rewrite files

Keys taken from the ROMs in Honda's own firmware update files, grouped by key set. Each was checked by running
that ROM's key check in an emulator: the computed key was accepted and a wrong key refused on 168 seeds. Only the
37805-RK2 (TL 3.7) has also been checked on a real ECU. A tuned ECU may not accept the stock key.

```
key = (rol32(seed + key1, R1) ^ ror32(seed + key2, R2) ^ (seed >> 16) * (seed & 0xFFFF)) + adder
```

This version's tool uses this table (`Class_Cypher.GetKey41`), picking the set by the algorithm byte the ECU sends
with its seed. The upstream tool had wrong rotate counts for 0x1A and 0x20, no adder for 0x08, and sent the 27 42 key
bytes in the wrong order.

Part prefixes are the letters after 37805- / 37806-, listed under the model Honda's files name for them; "?" means
the files name no model. A key value of 00 00 00 00 is a real zero, not a missing value.

**Engine computers (37805)**

| Model: part prefixes | Alg | Key 1 | R1 | Key 2 | R2 | Adder | Flash |
|---|---|---|---|---|---|---|---|
| Civic IMA / Civic: RMX; Civic: RNA, RNB, RND, RNE, RNF, RNT, RNX, RRA, RRB, RRD, RRH; ?: RNC, RNG, RNH, RNJ, RNL, RRC, RRF | 0x01 | AE 0D 23 FF | 2 | 40 65 58 B3 | 0 | 00 00 00 00 | 1 MB |
| ?: RSH, RSJ, RSP | 0x03 | BA 88 88 7B | 2 | 00 00 00 00 | 0 | 38 F1 EA BF | 1 MB |
| Ridgeline: RJE | 0x04 | 16 A4 AB B0 | 1 | BF E8 5A 6D | 0 | 00 00 00 00 | 1 MB |
| Pilot: RN0 | 0x05 | 41 92 50 35 | 3 | 94 FE 20 CB | 1 | 05 54 62 76 | 1 MB |
| MDX: RYE; ?: R8F | 0x06 | 84 AE 13 68 | 0 | 00 00 00 00 | 2 | 4C A5 82 63 | 1 MB, 2 MB |
| Odyssey: RV0 | 0x07 | 00 00 00 00 | 3 | 72 79 F2 0E | 0 | 8E 3E 8F AA | 1 MB |
| CR-V: REX, REZ, RZA, RZP; ?: RZS, RZT, RZV | 0x08 | 6D 75 32 AC | 2 | 9D 62 3B 64 | 0 | 3B 78 68 CF | 1 MB |
| TL: RDA, RDB; RL: RJA, RKG | 0x09 | BC 90 A7 5C | 3 | 41 B8 52 34 | 2 | 00 00 00 00 | 1 MB |
| Accord Crosstour: RBR; ?: R0N | 0x0A | 00 00 00 00 | 2 | C5 F3 66 46 | 3 | 69 67 2A DD | 2 MB |
| S2000: PCX, PZX; Fit/JAZZ: RP3 | 0x0B | FA FE CC 04 | 1 | E8 46 FD 92 | 0 | 16 72 94 BC | 1 MB |
| TSX / Accord: RL5; ?: RL6 | 0x0C | 00 00 00 00 | 0 | 25 84 E1 8A | 2 | BE 46 35 05 | 1 MB |
| TL: RK1, RK2 | 0x0D | 69 3C F0 77 | 3 | 68 B7 58 F9 | 3 | 00 00 00 00 | 2 MB |
| CR-Z: RTW | 0x0E | 00 00 00 00 | 0 | 44 3B BE 2E | 2 | 69 C6 6F 64 | 1 MB |
| ?: R37 | 0x0F | 00 00 00 00 | 2 | 6A B1 27 11 | 0 | DE 88 46 09 | 1 MB |
| Insight: RBJ; ?: RBK | 0x10 | 00 00 00 00 | 3 | F0 10 F4 AE | 0 | BE 8B 19 BB | 1 MB |
| RDX: R8A | 0x11 | 00 00 00 00 | 2 | 0F 18 2F 84 | 3 | 2A F4 53 2B | 1 MB |
| Fit/JAZZ: RB6, RC0, RC1; Fit ARIA/City: RD1, RD7; ?: RB0, RB1, RB2, RB7, RB9, RC8, RD8, RD9 | 0x13 | 27 AC 9F 6B | 0 | 00 00 00 00 | 1 | 8B 55 69 03 | 1 MB |
| ZDX: RP6; ?: RE0, RSL | 0x14 | 41 CE EC 74 | 2 | 00 00 00 00 | 3 | A7 5A 47 A4 | 1 MB |
| ?: R8K | 0x16 | AB DF 4D 17 | 3 | ED 7F 7A A4 | 0 | 00 00 00 00 | 1 MB |
| TSX: RL8 | 0x17 | 3E 3A 1B AE | 1 | 00 00 00 00 | 0 | 40 D4 AA 26 | 1 MB |
| Accord: R70, R71, R72, R74, R75, R77, R84; ?: R76, R78 | 0x19 | 00 00 00 00 | 2 | 5B C6 EC 76 | 3 | 56 E9 8B C6 | 2 MB |
| RDX: RWC; ?: RL9 | 0x1A | 67 E9 76 C1 | 0 | 78 3E 17 39 | 2 | 00 00 00 00 | 1 MB |
| Accord: R40, R41, R42, R43, R44, R46, R49; ?: R48 | 0x1B | 42 BB 4F C8 | 3 | 00 00 00 00 | 0 | 2A 52 E6 31 | 1 MB |
| Fit/JAZZ: RME | 0x1C | A2 95 1C 93 | 0 | 74 B4 40 E6 | 3 | 00 00 00 00 | 1 MB |
| Odyssey: RGL, RGM, RGW | 0x1F | 63 72 1C CA | 3 | 2B 77 37 41 | 2 | B7 46 B2 50 | 1 MB |
| Freed: RK8; ?: RD2, RK9 | 0x20 | 95 58 3E 2C | 0 | F3 96 B5 6F | 3 | 00 00 00 00 | 1 MB |

**Transmission computers (37806)**

| Model: part prefixes | Alg | Key 1 | R1 | Key 2 | R2 | Adder | Flash |
|---|---|---|---|---|---|---|---|
| MDX: RYE | 0x22 | 34 D4 7B 24 | 2 | BA F4 47 7A | 1 | CD C2 0B E6 | 1 MB |
| ?: RD2 | 0x24 | 90 40 75 3C | 1 | 28 4C 14 51 | 0 | 00 00 00 00 | 512 KB |
| ZDX: RP6 | 0x25 | 00 00 00 00 | 0 | 31 13 5F D1 | 3 | E9 09 63 53 | 1 MB |
| Insight: RBJ; ?: RBK | 0x26 | 00 00 00 00 | 2 | 11 24 93 80 | 3 | 80 DD 9B 0B | 512 KB |
| CR-Z: RTW | 0x28 | 64 2E B0 B8 | 3 | 6D 93 3F 13 | 1 | 00 00 00 00 | 512 KB |
| Pilot: RN0 | 0x29 | 00 00 00 00 | 1 | 04 88 B3 3D | 0 | EE A2 1D 19 | 1 MB |
| RL: RKG | 0x2A | 28 F1 7A 60 | 3 | 00 00 00 00 | 1 | 9E C4 A0 55 | 1 MB |
| ?: R8K | 0x2E | 7E 9C 33 C7 | 1 | 00 00 00 00 | 0 | 71 EF F2 9F | 512 KB |
| RDX: R8A | 0x2F | BF E9 D9 EA | 1 | 00 00 00 00 | 0 | 86 F9 BF 3D | 1 MB |
| ?: RE0, RSL | 0x33 | 00 00 00 00 | 0 | 4E DE 91 81 | 2 | 06 29 9B E5 | 512 KB |
| Odyssey: RV0 | 0x34 | D3 7E E6 A4 | 0 | F8 06 AF 67 | 2 | 95 B7 3E 14 | 1 MB |


## Credits

Original tool by Bouletmarc (BMDevs): [bouletmarc/HondaReflashTool](https://github.com/bouletmarc/HondaReflashTool).
Credits listed in the tool: Nii-Saan (RomRaider), Greg Hogan, Kalisto2002, Dmitry. The upstream repository has no
license file; this repository only adds the changes described above.
