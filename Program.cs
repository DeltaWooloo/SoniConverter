using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace S1ToS3KObjConv
{
    class ObjectEntry
    {
        public byte Id;
        public byte SubType;
        public ushort X;
        public ushort Y;
        public bool XFlip;
        public bool YFlip;
        public bool RememberState;
    }

    class Program
    {
        const int S1EntrySize = 6;
        static readonly byte[] Terminator = { 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00 };

        static readonly (int dx, int dy)[] RingSpacing =
        {
            (0x10, 0),      // horizontal tight
            (0x18, 0),      // horizontal normal
            (0x20, 0),      // horizontal wide
            (0, 0x10),      // vertical tight
            (0, 0x18),      // vertical normal
            (0, 0x20),      // vertical wide
            (0x10, 0x10),   // diagonal
            (0x18, 0x18),
            (0x20, 0x20),
            (-0x10, 0x10),
            (-0x18, 0x18),
            (-0x20, 0x20),
            (0x10, 8),
            (0x18, 0x10),
            (-0x10, 8),
            (-0x18, 0x10),
        };

        static ushort ReadU16BE(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        static void WriteU16BE(List<byte> outBytes, ushort value)
        {
            outBytes.Add((byte)(value >> 8));
            outBytes.Add((byte)(value & 0xFF));
        }

        static (List<ObjectEntry> entries, bool hadTerminator) ParseS1Layout(byte[] data)
        {
            var entries = new List<ObjectEntry>();
            bool hadTerminator = false;
            int off = 0;
            int n = data.Length;
            while (off + S1EntrySize <= n)
            {
                ushort x = ReadU16BE(data, off);
                if (x == 0xFFFF)
                {
                    hadTerminator = true;
                    break;
                }
                ushort yval = ReadU16BE(data, off + 2);
                bool yflip = (yval & 0x8000) != 0;
                bool xflip = (yval & 0x4000) != 0;
                ushort y = (ushort)(yval & 0x0FFF);
                byte idByte = data[off + 4];
                bool rememberState = (idByte & 0x80) != 0;
                byte objId = (byte)(idByte & 0x7F);
                byte subType = data[off + 5];

                entries.Add(new ObjectEntry
                {
                    Id = objId,
                    SubType = subType,
                    X = x,
                    Y = y,
                    XFlip = xflip,
                    YFlip = yflip,
                    RememberState = rememberState
                });
                off += S1EntrySize;
            }
            if (off + S1EntrySize > n && !hadTerminator)
            {
                int leftover = n - off;
                if (leftover > 0)
                    Console.Error.WriteLine($"  warning: {leftover} trailing byte(s) after last full entry, ignored");
            }
            return (entries, hadTerminator);
        }

        static List<(ushort x, ushort y)> ExpandRingString(ObjectEntry entry)
        {
            int rcnt = Math.Min(6, entry.SubType & 7) + 1;
            int rtyp = (entry.SubType >> 4) & 0x0F;
            if (rtyp >= RingSpacing.Length) rtyp = 0;
            var (dx, dy) = RingSpacing[rtyp];

            var rings = new List<(ushort, ushort)>();
            int x = entry.X;
            int y = entry.Y;
            for (int i = 0; i < rcnt; i++)
            {
                rings.Add(((ushort)(x & 0xFFFF), (ushort)(y & 0xFFFF)));
                x += dx;
                y += dy;
            }
            return rings;
        }

        static byte[] WriteS3KObject(ObjectEntry entry)
        {
            ushort yval = (ushort)(entry.Y & 0x0FFF);
            if (entry.XFlip) yval |= 0x2000;
            if (entry.YFlip) yval |= 0x4000;

            var outBytes = new List<byte>(6);
            WriteU16BE(outBytes, entry.X);
            WriteU16BE(outBytes, yval);
            outBytes.Add(entry.Id);
            outBytes.Add(entry.SubType);
            return outBytes.ToArray();
        }

        static byte[] WriteS3KRing(ushort x, ushort y)
        {
            var outBytes = new List<byte>(4);
            WriteU16BE(outBytes, x);
            WriteU16BE(outBytes, y);
            return outBytes.ToArray();
        }

        static void ConvertFile(string path, bool expandRings)
        {
            byte[] data = File.ReadAllBytes(path);
            var (entries, hadTerminator) = ParseS1Layout(data);

            string filename = Path.GetFileName(path);
            string srcDir = Path.GetDirectoryName(Path.GetFullPath(path));
            string outDir = Path.Combine(srcDir, "S3K_Converted");
            Directory.CreateDirectory(outDir);

            var objOut = new List<byte>();
            var ringPositions = new List<(ushort x, ushort y)>();
            int ringStringCount = 0;

            foreach (var e in entries)
            {
                if (e.Id == 0x25)
                {
                    if (expandRings)
                    {
                        ringStringCount++;
                        ringPositions.AddRange(ExpandRingString(e));
                        continue;
                    }
                    else
                    {
                        objOut.AddRange(WriteS3KObject(e));
                    }
                }
                else
                {
                    objOut.AddRange(WriteS3KObject(e));
                }
            }

            if (hadTerminator)
                objOut.AddRange(Terminator);

            string outObjPath = Path.Combine(outDir, filename);
            File.WriteAllBytes(outObjPath, objOut.ToArray());

            string ringPath = null;
            if (expandRings)
            {
                string rdir = Path.Combine(outDir, "Rings");
                Directory.CreateDirectory(rdir);
                ringPositions.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));

                var ringBytes = new List<byte>();
                ringBytes.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00 });
                foreach (var ring in ringPositions)
                    ringBytes.AddRange(WriteS3KRing(ring.x, ring.y));
                ringBytes.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });

                ringPath = Path.Combine(rdir, filename);
                File.WriteAllBytes(ringPath, ringBytes.ToArray());
            }

            Console.WriteLine($"{filename}:");
            Console.WriteLine($"  {entries.Count} object(s) converted");
            if (expandRings)
                Console.WriteLine($"  {ringStringCount} ring-string object(s) expanded into {ringPositions.Count} ring(s)");
            Console.WriteLine($"  -> {outObjPath}");
            if (ringPath != null)
                Console.WriteLine($"  -> {ringPath}");
            Console.WriteLine();
        }

        static bool AskRingMode()
        {
            while (true)
            {
                Console.Write(
                    "How would you like the rings layout positions be handled during the conversion?\n" +
                    "  [1] Expand into a separate rings file (only if you ported Sonic 3K's rings manager)\n" +
                    "  [2] Make it part of the object layout file\n" +
                    "Please enter (1/2): ");
                string choice = Console.ReadLine()?.Trim();
                if (choice == "1") return true;
                if (choice == "2") return false;
                Console.WriteLine("Please enter 1 or 2.\n");
            }
        }

        static int Main(string[] args)
        {
            var files = new List<string>();
            bool? expandRingsArg = null;

            foreach (var arg in args)
            {
                    files.Add(arg);
            }

            if (files.Count == 0)
            {
                Console.WriteLine("Drag one or more Sonic 1 object layout files onto this program.");
                Console.WriteLine("Press any key to close.");
                Console.ReadKey();
                return 0;
            }

            bool expandRings = expandRingsArg ?? AskRingMode();

            Console.WriteLine();
            foreach (var path in files)
            {
                if (!File.Exists(path))
                {
                    Console.WriteLine($"Skipping (not a file): {path}");
                    continue;
                }
                try
                {
                    ConvertFile(path, expandRings);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error converting {path}: {ex.Message}");
                }
            }

            Console.WriteLine("Done. Press any key to close.");
            Console.ReadKey();
            return 0;
        }
    }
}