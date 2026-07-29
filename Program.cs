using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace S1ToS3KObjConv
{
    class ObjectEntry
    {
        public byte Id;             // what object ID it is set in the object positions
        public byte SubType;        // extra settings for the object; for rings it's the count and spacing
        public ushort X;            // where it sits across the level
        public ushort Y;            // where it sits vertically
        public bool XFlip;          // flipped left-to-right
        public bool YFlip;          // flipped top-to-bottom
        public bool RememberState;  // whether the object stays put after you scroll away and come back
    }

    class Program
    {
        const int S1EntrySize = 6;  // one object takes up six bytes in Sonic 1
        // A special six-byte marker that goes at the very end of the object list. The
        // game reads objects until it sees this and then knows there are no more to read.
        static readonly byte[] Terminator = { 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00 };

        // The set of ways a row of rings can be arranged. Each entry is how far to move
        // for the next ring: the first number is sideways, the second is up or down.
        // A ring object stores a small number that picks one of these rows by its position
        // in this list, so the order here has to stay exactly as the games expect it.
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

        // Waits for a key press so the window doesn't vanish before the user can read it.
        static void WaitForKey()
        {
            if (Console.IsInputRedirected)
                return;
            try
            {
                Console.ReadKey();
            }
            catch (InvalidOperationException)
            {
                // No console available to read a key from; nothing to wait on, so just carry on.
            }
        }

        // Turns a path that starts with ~ into the user's home folder.
        static string ExpandHome(string path)
        {
            if (path == "~")
                return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (path.StartsWith("~/") || path.StartsWith("~\\"))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, path.Substring(2));
            }
            return path;
        }

        static ushort ReadU16BE(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        // The reverse of the above: split a two-byte number into its two halves and
        // write the bigger half first, keeping the same big-endian order the game expects.
        static void WriteU16BE(List<byte> outBytes, ushort value)
        {
            outBytes.Add((byte)(value >> 8));    // the top half of the number
            outBytes.Add((byte)(value & 0xFF));  // the bottom half
        }

        static (List<ObjectEntry> entries, bool hadTerminator) ParseS1Layout(byte[] data)
        {
            var entries = new List<ObjectEntry>();
            bool hadTerminator = false;
            int off = 0;                    // where we currently are in the file
            int n = data.Length;
            while (off + S1EntrySize <= n)  // keep going while there's room for another whole object
            {
                ushort x = ReadU16BE(data, off);
                if (x == 0xFFFF)            // this value where the X should be means we've hit the end
                {
                    hadTerminator = true;
                    break;
                }
                // To save space, Sonic 1 crams the Y position and the two flip switches
                // into the same two-byte value. The very top switch turns on up-down
                // flipping, the next one turns on left-right flipping, and everything
                // below that is the actual Y position. We pull those three pieces apart here.
                ushort yval = ReadU16BE(data, off + 2);
                bool yflip = (yval & 0x8000) != 0;    // is the top switch on?
                bool xflip = (yval & 0x4000) != 0;    // is the next switch on?
                ushort y = (ushort)(yval & 0x0FFF);   // and this is the position that's left over

                // The same trick is used again in the ID byte: the topmost bit is the
                // "remember me" switch, and the rest of the byte is the object's ID number.
                byte idByte = data[off + 4];
                bool rememberState = (idByte & 0x80) != 0;  // top bit: should the game remember this object?
                byte objId = (byte)(idByte & 0x7F);         // the remaining bits are the ID itself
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
                off += S1EntrySize;        // move on to the next one
            }
            // If the file just ran out before an end marker, warn about the odd bytes left over.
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
            // A ring object squeezes two facts into its single subtype value: how many
            // rings there are, and how they're spaced out. The lower part is the count
            // (stored as one less than the real number, so we add one back), and Sonic 1
            // never lets a single object hold more than seven rings.
            int rcnt = Math.Min(6, entry.SubType & 7) + 1;
            // The upper part is a number that picks one of the spacings from our list
            int rtyp = (entry.SubType >> 4) & 0x0F;
            if (rtyp >= RingSpacing.Length) rtyp = 0;  // if it points at a spacing we don't have, fall back to the first
            var (dx, dy) = RingSpacing[rtyp];

            var rings = new List<(ushort, ushort)>();
            int x = entry.X;
            int y = entry.Y;
            // Lay the rings down one at a time, stepping along by the spacing each time.
            for (int i = 0; i < rcnt; i++)
            {
                // Keep each position within the two-byte range the game uses for coordinates.
                rings.Add(((ushort)(x & 0xFFFF), (ushort)(y & 0xFFFF)));
                x += dx;
                y += dy;
            }
            return rings;
        }

        static byte[] WriteS3KObject(ObjectEntry entry)
        {
            // Build the combined Y-and-flips value the same way the game reads it back:
            // start with just the position, then switch on the flip bits if they're set.
            // Sonic 3K uses different bits for these switches than Sonic 1 does.
            ushort yval = (ushort)(entry.Y & 0x0FFF);   // the position part on its own
            if (entry.XFlip) yval |= 0x2000;            // turn on left-right flipping
            if (entry.YFlip) yval |= 0x4000;            // turn on up-down flipping

            var outBytes = new List<byte>(6);
            WriteU16BE(outBytes, entry.X);
            WriteU16BE(outBytes, yval);
            outBytes.Add(entry.Id);       // Sonic 3K gives the ID a whole byte to itself, with no switch sharing it
            outBytes.Add(entry.SubType);
            return outBytes.ToArray();
        }

        static byte[] WriteS3KRing(ushort x, ushort y)
        {
            // In Sonic 3K a ring is nothing more than a spot on the map, so we only write its position.
            var outBytes = new List<byte>(4);
            WriteU16BE(outBytes, x);
            WriteU16BE(outBytes, y);
            return outBytes.ToArray();
        }

        // Sonic 3K -> Sonic 1 conversion

        const int S3KEntrySize = 6;

        // Reads a Sonic 3K object file. The objects are laid out almost the same as
        // Sonic 1's (position, flags, ID, subtype), the only real difference being
        // where the flip flags live, which WriteS3KObject sets up.
        static (List<ObjectEntry> entries, bool hadTerminator) ParseS3KLayout(byte[] data)
        {
            var entries = new List<ObjectEntry>();
            bool hadTerminator = false;
            int off = 0;
            int n = data.Length;
            while (off + S3KEntrySize <= n)
            {
                ushort x = ReadU16BE(data, off);
                if (x == 0xFFFF)           // Sonic 3K ends its list the same way Sonic 1 does
                {
                    hadTerminator = true;
                    break;
                }
                // Same idea as Sonic 1: the Y value carries the position plus the two flip
                // switches, just using different switch positions. We separate them out again.
                ushort yval = ReadU16BE(data, off + 2);
                bool xflip = (yval & 0x2000) != 0;    // left-right flip switch
                bool yflip = (yval & 0x4000) != 0;    // up-down flip switch
                ushort y = (ushort)(yval & 0x0FFF);   // the position underneath them
                byte objId = data[off + 4];   // here the whole byte is the ID; Sonic 3K keeps no "remember" switch with it
                byte subType = data[off + 5];

                entries.Add(new ObjectEntry
                {
                    Id = objId,
                    SubType = subType,
                    X = x,
                    Y = y,
                    XFlip = xflip,
                    YFlip = yflip,
                    RememberState = false     // Sonic 3K has no way to store this, so we leave it off
                });
                off += S3KEntrySize;
            }
            return (entries, hadTerminator);
        }

        // Reads a Sonic 3K ring file and hands back a plain list of ring positions.
        // The file is just one ring position after another, sometimes with a little
        // padding at the start and an end marker at the finish (which is what this
        // tool writes out). We quietly skip past both of those if they're there.
        static List<(ushort x, ushort y)> ParseS3KRings(byte[] data)
        {
            var rings = new List<(ushort, ushort)>();
            int off = 0;
            int n = data.Length;
            // If the file opens with four blank (zero) bytes of padding, step over them.
            if (n >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 0)
                off = 4;
            while (off + 4 <= n)          // every ring takes four bytes, an X and a Y
            {
                ushort x = ReadU16BE(data, off);
                ushort y = ReadU16BE(data, off + 2);
                // A ring whose X and Y are both maxed out isn't a real ring; it's the
                // marker the game uses to say the list is finished.
                if (x == 0xFFFF && y == 0xFFFF)
                    break;
                rings.Add((x, y));
                off += 4;
            }
            return rings;
        }

        static byte[] WriteS1Object(ObjectEntry entry)
        {
            // Put the position and the two flip switches back together into one value,
            // in the bit positions Sonic 1 expects (which differ from Sonic 3K's).
            ushort yval = (ushort)(entry.Y & 0x0FFF);   // start with the position
            if (entry.YFlip) yval |= 0x8000;            // add the up-down flip switch
            if (entry.XFlip) yval |= 0x4000;            // add the left-right flip switch

            // The ID and the "remember me" switch share one byte, so combine them too.
            byte idByte = (byte)(entry.Id & 0x7F);   // the ID takes up most of the byte
            if (entry.RememberState) idByte |= 0x80; // and the top bit is the remember switch

            var outBytes = new List<byte>(S1EntrySize);
            WriteU16BE(outBytes, entry.X);
            WriteU16BE(outBytes, yval);
            outBytes.Add(idByte);
            outBytes.Add(entry.SubType);
            return outBytes.ToArray();
        }

        // This is the opposite of ExpandRingString. Sonic 3K scatters rings around as
        // individual dots, but Sonic 1 likes to describe a whole row of rings with a
        // single object. So we look for rings that line up in a neat evenly-spaced row
        // and bundle each row back into one Sonic 1 ring object. We always grab the
        // longest row we can find so we end up with as few objects as possible.
        static List<ObjectEntry> PackRingsForS1(List<(ushort x, ushort y)> rings)
        {
            var result = new List<ObjectEntry>();
            if (rings == null || rings.Count == 0) return result;  // no rings, nothing to do

            // Put the rings in a tidy order so ones that belong together show up near each other.
            var sorted = rings
                .OrderBy(r => r.y).ThenBy(r => r.x)
                .ToList();
            bool[] used = new bool[sorted.Count];  // remembers which rings we've already bundled up

            // A quick way to find a ring by its position instead of searching the whole list.
            // If two rings sit on the exact same spot, we just take them one at a time.
            var index = new Dictionary<(ushort, ushort), List<int>>();
            for (int i = 0; i < sorted.Count; i++)
            {
                if (!index.TryGetValue(sorted[i], out var list))
                    index[sorted[i]] = list = new();
                list.Add(i);
            }

            // Hands back a ring sitting at this spot that we haven't used yet, or -1 if there isn't one.
            int FindUnused((ushort x, ushort y) pos)
            {
                if (!index.TryGetValue(pos, out var list)) return -1;
                foreach (int idx in list)
                    if (!used[idx]) return idx;
                return -1;
            }

            const int MaxRun = 7; // Sonic 1 can only fit seven rings in one object

            for (int i = 0; i < sorted.Count; i++)
            {
                if (used[i]) continue;   // skip it if a previous row already grabbed this one

                // Try each spacing in turn and remember which one gives us the longest row.
                int bestType = -1, bestLen = 1;
                for (int t = 0; t < RingSpacing.Length; t++)
                {
                    var (dx, dy) = RingSpacing[t];
                    if (dx == 0 && dy == 0) continue;   // the "don't move" spacing is no use to us

                    int len = 1;
                    int cx = sorted[i].x, cy = sorted[i].y;
                    // Follow this spacing step by step to see how far the row goes, without claiming anything yet.
                    var probe = new List<int> { i };
                    while (len < MaxRun)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        // A coordinate has to fit in two bytes, so if the next spot would
                        // fall outside that range, this row can't continue.
                        if (nx < 0 || nx > 0xFFFF || ny < 0 || ny > 0xFFFF) break;
                        int found = FindUnused(((ushort)nx, (ushort)ny));
                        // Stop if there's no ring next in line, or we'd be counting one twice.
                        if (found == -1 || probe.Contains(found)) break;
                        probe.Add(found);
                        cx = nx; cy = ny; len++;   // the row keeps going, so step along
                    }
                    if (len > bestLen) { bestLen = len; bestType = t; }
                }

                // If nothing lined up next to it, it's just a lone ring on its own.
                int type = bestType == -1 ? 0 : bestType;
                var (sdx, sdy) = RingSpacing[type];

                // Walk the winning row again, this time marking each ring as taken.
                int px = sorted[i].x, py = sorted[i].y;
                for (int k = 0; k < bestLen; k++)
                {
                    int idx = FindUnused(((ushort)px, (ushort)py));
                    if (idx != -1) used[idx] = true;
                    px += sdx; py += sdy;
                }

                // Save the whole row as a single Sonic 1 ring object. This does exactly the
                // reverse of ExpandRingString: we build the one subtype value by putting the
                // count in the lower part (again as one-less-than-the-real-number) and the
                // spacing choice in the upper part, so the game can split them back apart later.
                result.Add(new ObjectEntry
                {
                    Id = 0x25,   // the ID that means "a row of rings"
                    SubType = (byte)(((bestLen - 1) & 7) | (type << 4)),
                    X = sorted[i].x,   // the object sits where the first ring of the row is
                    Y = sorted[i].y,
                    RememberState = true
                });
            }
            return result;
        }

        // Some objects have a different ID (and sometimes a different subtype) in Sonic 3K
        // than they do in Sonic 1, even though they're the same thing in the game. When the
        // user asks us to convert known objects, we swap those over here so they still work
        // after the conversion. Anything we don't have a rule for is left exactly as it was.
        static void MapKnownObjectS1ToS3K(ObjectEntry e)
        {
            switch (e.Id)
            {
                case 0x26:  // Spikes
                    e.Id = 1;
                    switch (e.SubType)
                    {
                        case 1: e.SubType = 2; break;
                        case 2: e.SubType = 1; break;
                        case 3: e.SubType = 4; break;
                        case 4: e.SubType = 7; break;
                        case 5: e.SubType = 8; break;
                        case 6: e.SubType = 3; break;
                        case 7: e.SubType = 9; break;
                        case 8: e.SubType = 9; break;
                        case 9: e.SubType = 10; break;
                    }
                    break;
                case 0x64:  // Signpost
                    e.Id = 0x54;
                    break;
            }
        }

        // The same idea going the other way: swap the objects we recognise from their Sonic 3K
        // numbers back to their Sonic 1 ones.
        
        // Note the spikes subtype mapping isn't a perfect round-trip, since Sonic 3K has a few
        // subtypes that Sonic 1 doesn't, so some of them land on the closest match.
        static void MapKnownObjectS3KToS1(ObjectEntry e)
        {
            switch (e.Id)
            {
                case 1:  // Spikes
                    e.Id = 0x26;
                    switch (e.SubType)
                    {
                        case 1: e.SubType = 2; break;
                        case 2: e.SubType = 1; break;
                        case 3: e.SubType = 6; break;
                        case 4: e.SubType = 3; break;
                        case 5: e.SubType = 4; break;
                        case 6: e.SubType = 4; break;
                        case 7: e.SubType = 4; break;
                        case 8: e.SubType = 5; break;
                        case 9: e.SubType = 7; break;
                        case 10: e.SubType = 9; break;
                    }
                    break;
                case 0x54:  // Signpost
                    e.Id = 0x64;
                    break;
            }
        }

        static void ConvertFile(string path, bool expandRings, bool convertKnownObjects, bool keepS1Objects)
        {
            byte[] data = File.ReadAllBytes(path);
            var (entries, hadTerminator) = ParseS1Layout(data);

            string filename = Path.GetFileName(path);
            string srcDir = Path.GetDirectoryName(Path.GetFullPath(path));
            // We put everything in its own folder so the original file stays as it was.
            string outDir = Path.Combine(srcDir, "S3K_Converted");
            Directory.CreateDirectory(outDir);

            var objOut = new List<byte>();                        // the object file we're building up
            var ringPositions = new List<(ushort x, ushort y)>(); // rings we've pulled out to save separately
            int ringStringCount = 0;                              // how many ring objects we unpacked

            foreach (var e in entries)
            {
                if (e.Id == 0x25)   // this one is a string of rings
                {
                    if (expandRings)
                    {
                        // Spread the row of rings out into loose rings and don't keep the object itself.
                        ringStringCount++;
                        ringPositions.AddRange(ExpandRingString(e));
                        continue;
                    }
                    else
                    {
                        // We're leaving rings among the objects, so just copy it over as-is.
                        objOut.AddRange(WriteS3KObject(e));
                    }
                }
                else if (keepS1Objects)
                {
                    // Just convert the rings, keep object format the same.
                    objOut.AddRange(WriteS1Object(e));
                }
                else
                {
                    // Swap over the ID/subtype first if the user wants known objects converted.
                    if (convertKnownObjects)
                        MapKnownObjectS1ToS3K(e);
                    objOut.AddRange(WriteS3KObject(e));
                }
            }

            if (hadTerminator)
                objOut.AddRange(Terminator);   // put the end marker back if the original had one

            string outObjPath = Path.Combine(outDir, filename);
            File.WriteAllBytes(outObjPath, objOut.ToArray());

            string ringPath = null;
            if (expandRings)
            {
                // Save all the rings we collected into their own Sonic 3K ring file.
                string rdir = Path.Combine(outDir, "Rings");
                Directory.CreateDirectory(rdir);
                // Sonic 3K wants its rings ordered left-to-right (and top-to-bottom for ties) when it loads them.
                ringPositions.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));

                var ringBytes = new List<byte>();
                ringBytes.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00 });  // a bit of padding at the front
                foreach (var ring in ringPositions)
                    ringBytes.AddRange(WriteS3KRing(ring.x, ring.y));
                ringBytes.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });  // marker saying the rings are done

                ringPath = Path.Combine(rdir, filename);
                File.WriteAllBytes(ringPath, ringBytes.ToArray());
            }

            Console.WriteLine($"{filename}:");
            if (keepS1Objects)
                Console.WriteLine($"  {entries.Count} object(s) kept in Sonic 1 format");
            else
                Console.WriteLine($"  {entries.Count} object(s) converted");
            if (expandRings)
                Console.WriteLine($"  {ringStringCount} ring-string object(s) expanded into {ringPositions.Count} ring(s)");
            Console.WriteLine($"  -> {outObjPath}");
            if (ringPath != null)
                Console.WriteLine($"  -> {ringPath}");
            Console.WriteLine();
        }

        // The other direction: take a Sonic 3K object file and its separate ring file,
        // fold the loose rings back into Sonic 1's row-of-rings objects, and write out
        // a Sonic 1 object file. If we aren't told exactly where the ring file is, we
        // look for it next to the object file or in a nearby "Rings" folder.
        static void ConvertFileS3KToS1(string objPath, string? ringPathOverride, bool convertKnownObjects)
        {
            byte[] objData = File.ReadAllBytes(objPath);
            var (entries, _) = ParseS3KLayout(objData);

            string filename = Path.GetFileName(objPath);
            string srcDir = Path.GetDirectoryName(Path.GetFullPath(objPath)) ?? ".";
            // Same idea as the other direction: keep the results in their own folder.
            string outDir = Path.Combine(srcDir, "S1_Converted");
            Directory.CreateDirectory(outDir);

            // Figure out where the ring file is: use the one we were handed, or go looking.
            string? ringPath = ringPathOverride;
            if (ringPath == null)
            {
                string sameDir = Path.Combine(srcDir, filename);
                string ringsSubdir = Path.Combine(srcDir, "Rings", filename);
                // First choice is a "Rings" folder, since that's what the other direction makes.
                if (File.Exists(ringsSubdir)) ringPath = ringsSubdir;
                // Otherwise a same-named file sitting right next to it will do, as long as it isn't the object file itself.
                else if (File.Exists(sameDir) && !string.Equals(sameDir, Path.GetFullPath(objPath), StringComparison.OrdinalIgnoreCase))
                    ringPath = sameDir;
            }

            List<(ushort x, ushort y)> rings = new();
            if (ringPath != null && File.Exists(ringPath))
                rings = ParseS3KRings(File.ReadAllBytes(ringPath));

            // Bundle the loose rings back into Sonic 1's tidy row-of-rings objects.
            var packedRingObjs = PackRingsForS1(rings);

            var objOut = new List<byte>();
            foreach (var e in entries)              // the normal objects go in first
            {
                // Swap over the ID/subtype first if the user wants known objects converted.
                if (convertKnownObjects)
                    MapKnownObjectS3KToS1(e);
                objOut.AddRange(WriteS1Object(e));
            }
            foreach (var e in packedRingObjs)       // then the ring objects we just built
                objOut.AddRange(WriteS1Object(e));

            // Cap it off with Sonic 1's end marker so the game knows that's everything.
            objOut.AddRange(Terminator);

            string outObjPath = Path.Combine(outDir, filename);
            File.WriteAllBytes(outObjPath, objOut.ToArray());

            Console.WriteLine($"{filename}:");
            Console.WriteLine($"  {entries.Count} object(s) converted");
            if (ringPath != null)
                Console.WriteLine($"  {rings.Count} ring(s) packed into {packedRingObjs.Count} ring-string object(s)");
            else
                Console.WriteLine("  no ring file found; rings skipped");
            Console.WriteLine($"  -> {outObjPath}");
            Console.WriteLine();
        }

        // Ask which way the user wants to convert, and keep asking until they pick one.
        static bool AskDirection()
        {
            while (true)
            {
                Console.Write(
                    "Which direction do you want to convert?\n" +
                    "  [1] Sonic 1 -> Sonic 3K\n" +
                    "  [2] Sonic 3K -> Sonic 1\n" +
                    "Please enter (1/2): ");
                string choice = Console.ReadLine()?.Trim();
                if (choice == "1") return true;   // yes, Sonic 1 to Sonic 3K
                if (choice == "2") return false;  // the other way round
                Console.WriteLine("Please enter 1 or 2.\n");  // anything else, and we ask one more time
            }
        }

        // Ask whether known objects should have their IDs swapped to the Sonic 3K equivalents.
        // Only worth asking about when going from Sonic 1 to Sonic 3K.
        static bool AskConvertKnownObjects(bool s1ToS3K)
        {
            string targetGame = s1ToS3K ? "Sonic 3K" : "Sonic 1";
            while (true)
            {
                Console.Write(
                    $"Should objects that exist in both games be renumbered to their {targetGame} versions?\n" +
                    "  [1] Yes, convert the ones I know about (recommended)\n" +
                    "  [2] No, leave every object's ID exactly as it is\n" +
                    "Please enter (1/2): ");
                string choice = Console.ReadLine()?.Trim();
                if (choice == "1") return true;   // renumber the known objects
                if (choice == "2") return false;  // leave everything alone
                Console.WriteLine("Please enter 1 or 2.\n");
            }
        }

        // Ask whether to leave the objects in Sonic 1 format and only convert the rings.
        // Only offered when the rings are being split into their own file.
        static bool AskKeepS1Objects()
        {
            while (true)
            {
                Console.Write(
                    "Do you want to keep the object positions in Sonic 1 format and only convert the rings?\n" +
                    "  [1] Yes, leave the objects as Sonic 1 and just move the rings into their own file\n" +
                    "  [2] No, convert the objects to Sonic 3K as well\n" +
                    "Please enter (1/2): ");
                string choice = Console.ReadLine()?.Trim();
                if (choice == "1") return true;   // objects stay Sonic 1, only the rings get converted
                if (choice == "2") return false;  // convert everything as normal
                Console.WriteLine("Please enter 1 or 2.\n");
            }
        }

        // Ask how the rings should come out. This only matters when going from Sonic 1 to Sonic 3K.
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
                if (choice == "1") return true;   // give the rings their own file
                if (choice == "2") return false;  // leave the rings in with the objects
                Console.WriteLine("Please enter 1 or 2.\n");
            }
        }

        static int Main(string[] args)
        {
            var files = new List<string>();
            bool? expandRingsArg = null;

            // Work through what was passed in (or dropped onto the program). Each argument is
            // either a file to convert, a folder to search for .bin files, or the -folder flag
            // that marks the next argument as a folder to search.
            bool nextIsFolder = false;
            foreach (var arg in args)
            {
                // The -folder / -f flag just says "the next path is a folder", which is handy
                // if you want to be explicit or point at something without a .bin in the name.
                if (!nextIsFolder && (arg.Equals("-folder", StringComparison.OrdinalIgnoreCase)
                                   || arg.Equals("-f", StringComparison.OrdinalIgnoreCase)))
                {
                    nextIsFolder = true;
                    continue;
                }

                string target = ExpandHome(arg);   // turn a leading ~ into the home folder
                if (nextIsFolder || Directory.Exists(target))
                {
                    nextIsFolder = false;
                    if (!Directory.Exists(target))
                    {
                        Console.WriteLine($"Skipping (not a folder): {arg}");
                        continue;
                    }
                    // Grab every .bin file directly inside the folder and queue them all up.
                    string[] found = Directory.GetFiles(target, "*.bin");
                    if (found.Length == 0)
                        Console.WriteLine($"No .bin files found in folder: {arg}");
                    files.AddRange(found);
                }
                else
                {
                    files.Add(target);   // a plain file path
                }
            }

            // If nothing was handed to us, the user probably just double-clicked it, so explain what to do.
            if (files.Count == 0)
            {
                Console.WriteLine("Drag one or more object layout files (or a folder of them) onto this program.");
                Console.WriteLine("You can also run it from a terminal: SoniConverter file1.bin file2.bin");
                Console.WriteLine("Or point it at a folder: SoniConverter -folder path/to/layouts");
                Console.WriteLine("Press any key to close.");
                WaitForKey();
                return 0;
            }

            bool s1ToS3K = AskDirection();
            // The ring question only applies when going to Sonic 3K, so skip it otherwise.
            bool expandRings = s1ToS3K && (expandRingsArg ?? AskRingMode());

            // When we're pulling the rings out into their own file, offer to leave the objects
            // alone in Sonic 1 format and only convert the rings. If they say yes, there's no
            // point asking about known-object conversion, since we're not touching the objects.
            bool keepS1Objects = s1ToS3K && expandRings && AskKeepS1Objects();
            bool convertKnownObjects = !keepS1Objects && AskConvertKnownObjects(s1ToS3K);

            Console.WriteLine();
            foreach (var path in files)
            {
                if (!File.Exists(path))
                {
                    Console.WriteLine($"Skipping (not a file): {path}");  // if it's not really there, just move on
                    continue;
                }
                try
                {
                    // Send the file off to whichever converter matches the direction they chose.
                    if (s1ToS3K)
                        ConvertFile(path, expandRings, convertKnownObjects, keepS1Objects);
                    else
                        ConvertFileS3KToS1(path, null, convertKnownObjects);   // we'll find the ring file ourselves
                }
                catch (Exception ex)
                {
                    // If one file trips up, say so but carry on with the rest.
                    Console.WriteLine($"Error converting {path}: {ex.Message}");
                }
            }

            Console.WriteLine("Done. Press any key to close.");
            WaitForKey();
            return 0;
        }
    }
}