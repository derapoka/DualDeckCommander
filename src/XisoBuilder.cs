using System.Text;

namespace DualDeckCommander;

/// <summary>
/// Xbox / Xbox 360 lemezkép (XISO, XDVDFS fájlrendszer) készítése egy mappából – a kibontott játékból.
/// A szerkezet az extract-xiso (XboxDev) „create” módjáét követi: gyökértábla a 0x108. szektorban,
/// kiegyensúlyozott bináris fa könyvtáranként, 0xFF kitöltés, ECMA-119 azonosító a 0x8000 címen.
/// Az XBE fájlokat nem módosítja (nincs „media patch”), a fájlok bitre azonosan kerülnek be.
/// </summary>
internal static class XisoBuilder
{
    public const int Sector = 2048;
    private const uint RootSector = 0x108;
    private const int HeaderOffset = 0x10000;
    private const int FileModulus = 0x10000;
    private const byte Pad = 0xFF;
    private const byte AttrDir = 0x10, AttrArchive = 0x20;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("MICROSOFT*XBOX*MEDIA");
    private static readonly Encoding NameEncoding = Encoding.Latin1;

    /// <summary>Ezeket a Windows által létrehozott fájlokat kihagyjuk.</summary>
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", ".DS_Store" };

    internal sealed class Node
    {
        public string Name = "";
        public byte[] NameBytes = Array.Empty<byte>();
        public string SourcePath = "";
        public bool IsDir;
        public long Size;                       // fájlnál a méret; könyvtárnál a tábla mérete
        public List<Node> Children = new();
        public Node? Left, Right, TreeRoot;     // könyvtár fája
        public uint StartSector;
        public int TableOffset;                 // a szülő táblájában
    }

    /// <summary>Az elkészítendő lemezkép terve (a beolvasás eredménye).</summary>
    internal sealed class Plan
    {
        public Node Root = null!;
        public string SourceDir = "";
        public long TotalSectors;
        public long FileBytes;
        public int FileCount, DirCount;
        public List<string> Skipped = new();
        /// <summary>„Xbox 360”, „Xbox” vagy null (nincs indítófájl a gyökérben).</summary>
        public string? Platform;
        public long ImageSize => TotalSectors * Sector;
    }

    // =========================================================================
    //  Beolvasás és elrendezés
    // =========================================================================

    public static Plan CreatePlan(string sourceDir, CancellationToken ct = default)
    {
        var plan = new Plan { SourceDir = sourceDir };
        plan.Root = Scan(new DirectoryInfo(sourceDir), plan, ct, true);
        if (plan.Root.Children.Count == 0) throw new InvalidDataException("A mappa üres – nincs miből lemezképet készíteni.");

        bool Has(string n) => plan.Root.Children.Any(c => !c.IsDir && c.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        plan.Platform = Has("default.xex") ? "Xbox 360" : Has("default.xbe") ? "Xbox" : null;

        // táblák mérete, majd a szektorok kiosztása (extract-xiso sorrend)
        ComputeTableSizes(plan.Root);
        uint next = RootSector;
        plan.Root.StartSector = next;
        next += NSectors(plan.Root.Size);
        AssignSectors(plan.Root, ref next);

        long end = (long)next * Sector;
        end += (FileModulus - end % FileModulus) % FileModulus;
        plan.TotalSectors = end / Sector;
        return plan;
    }

    private static Node Scan(DirectoryInfo dir, Plan plan, CancellationToken ct, bool isRoot = false)
    {
        var node = new Node { Name = dir.Name, IsDir = true, SourcePath = dir.FullName };
        if (!isRoot) plan.DirCount++;
        foreach (var fsi in dir.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (Skip.Contains(fsi.Name)) { plan.Skipped.Add(fsi.FullName); continue; }
            if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0 && fsi is DirectoryInfo)
            {
                plan.Skipped.Add(fsi.FullName + " (hivatkozás)");
                continue;
            }

            var bytes = EncodeName(fsi.Name, fsi.FullName);
            if (fsi is DirectoryInfo sub)
            {
                var child = Scan(sub, plan, ct);
                child.NameBytes = bytes;
                node.Children.Add(child);
            }
            else if (fsi is FileInfo fi)
            {
                if (fi.Length > uint.MaxValue)
                    throw new InvalidDataException($"Túl nagy fájl (4 GB felett), az Xbox fájlrendszer nem tudja tárolni:\n{fi.FullName}");
                node.Children.Add(new Node { Name = fi.Name, NameBytes = bytes, SourcePath = fi.FullName, Size = fi.Length });
                plan.FileCount++;
                plan.FileBytes += fi.Length;
            }
        }
        node.Children.Sort((a, b) => CompareKey(a.NameBytes, b.NameBytes));
        for (int i = 1; i < node.Children.Count; i++)
            if (CompareKey(node.Children[i - 1].NameBytes, node.Children[i].NameBytes) == 0)
                throw new InvalidDataException($"Két elem neve csak kis- és nagybetűben tér el – az Xbox nem tudja megkülönböztetni őket:\n{node.Children[i - 1].SourcePath}\n{node.Children[i].SourcePath}");
        node.TreeRoot = BuildTree(node.Children, 0, node.Children.Count - 1);
        return node;
    }

    private static byte[] EncodeName(string name, string full)
    {
        foreach (char c in name)
            if (c > 0xFF)
                throw new InvalidDataException($"A név olyan karaktert tartalmaz, amit az Xbox fájlrendszer nem tud tárolni („{c}”):\n{full}");
        var b = NameEncoding.GetBytes(name);
        if (b.Length > 255) throw new InvalidDataException($"Túl hosszú név (legfeljebb 255 karakter):\n{full}");
        return b;
    }

    /// <summary>Az Xbox (és az extract-xiso) összehasonlítása: csak az a–z nagybetűsítve, előjeles bájtok.</summary>
    internal static int CompareKey(byte[] a, byte[] b)
    {
        for (int i = 0; ; i++)
        {
            int x = i < a.Length ? (sbyte)a[i] : 0, y = i < b.Length ? (sbyte)b[i] : 0;
            if (x >= 'a' && x <= 'z') x -= 32;
            if (y >= 'a' && y <= 'z') y -= 32;
            if (x == 0) return y == 0 ? 0 : -1;
            if (y == 0) return 1;
            if (x != y) return x < y ? -1 : 1;
        }
    }

    private static Node? BuildTree(List<Node> sorted, int lo, int hi)
    {
        if (lo > hi) return null;
        int mid = (lo + hi + 1) / 2;
        var n = sorted[mid];
        n.Left = BuildTree(sorted, lo, mid - 1);
        n.Right = BuildTree(sorted, mid + 1, hi);
        return n;
    }

    /// <summary>A fa csomópontjai „prefix” sorrendben (csomópont, bal, jobb) – a tábla is így épül.</summary>
    private static IEnumerable<Node> Prefix(Node? n)
    {
        if (n == null) yield break;
        var stack = new Stack<Node>();
        stack.Push(n);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            yield return x;
            if (x.Right != null) stack.Push(x.Right);
            if (x.Left != null) stack.Push(x.Left);
        }
    }

    private static int EntryLength(Node n)
    {
        int len = 14 + n.NameBytes.Length;
        return len + (4 - len % 4) % 4;
    }

    private static uint NSectors(long bytes) => (uint)((bytes + Sector - 1) / Sector);

    private static void ComputeTableSizes(Node dir)
    {
        if (dir.Children.Count == 0) { dir.Size = Sector; return; }   // üres könyvtár: egy 0xFF szektor
        long size = 0;
        foreach (var n in Prefix(dir.TreeRoot))
        {
            int len = EntryLength(n);
            if (NSectors(size + len) > NSectors(size)) size += (Sector - size % Sector) % Sector;  // bejegyzés nem lóghat át
            n.TableOffset = (int)size;
            size += len;
        }
        dir.Size = size;
        foreach (var sub in dir.Children.Where(c => c.IsDir)) ComputeTableSizes(sub);
    }

    private static void AssignSectors(Node dir, ref uint next)
    {
        foreach (var n in Prefix(dir.TreeRoot).Where(n => !n.IsDir))
        {
            n.StartSector = next;
            next += NSectors(n.Size);
        }
        foreach (var n in Prefix(dir.TreeRoot).Where(n => n.IsDir))
        {
            n.StartSector = next;
            if (n.Children.Count == 0) { next += 1; continue; }
            next += NSectors(n.Size);
            AssignSectors(n, ref next);
        }
    }

    // =========================================================================
    //  Írás
    // =========================================================================

    /// <summary>
    /// A lemezkép megírása. <paramref name="progress"/>: (aktuális forrásfájl, eddig írt adatbájtok).
    /// Megszakítás vagy hiba esetén a félkész kimenet törlődik.
    /// </summary>
    public static void Write(Plan plan, string outputPath, Action<string, long>? progress, CancellationToken ct)
    {
        bool ok = false;
        try
        {
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            fs.SetLength(plan.ImageSize);

            WriteVolumeDescriptors(fs, plan.TotalSectors);
            WriteHeader(fs, plan.Root);

            long done = 0;
            var buffer = new byte[1 << 20];
            WriteDirectory(fs, plan.Root, buffer, ref done, progress, ct);

            fs.Flush();
            ok = true;
        }
        finally
        {
            if (!ok) try { File.Delete(outputPath); } catch { }
        }
    }

    private static void WriteVolumeDescriptors(FileStream fs, long totalSectors)
    {
        var s = new byte[Sector * 2];
        s[0] = 1; Encoding.ASCII.GetBytes("CD001").CopyTo(s, 1); s[6] = 1;
        BitConverter.GetBytes((uint)totalSectors).CopyTo(s, 80);
        var be = BitConverter.GetBytes((uint)totalSectors); Array.Reverse(be); be.CopyTo(s, 84);
        new byte[] { 1, 0, 0, 1, 1, 0, 0, 1, 0, 8, 8, 0 }.CopyTo(s, 120);
        for (int i = 190; i < 813; i++) s[i] = 0x20;
        for (int d = 0; d < 4; d++)                       // 4 dátum: 16 × '0' + lezáró nulla
            for (int i = 0; i < 16; i++) s[813 + d * 17 + i] = (byte)'0';
        s[813 + 4 * 17] = 1;
        s[Sector] = 0xFF; Encoding.ASCII.GetBytes("CD001").CopyTo(s, Sector + 1); s[Sector + 6] = 1;
        fs.Position = 0x8000;
        fs.Write(s);
    }

    private static void WriteHeader(FileStream fs, Node root)
    {
        var h = new byte[Sector];
        Magic.CopyTo(h, 0);
        BitConverter.GetBytes(root.StartSector).CopyTo(h, 20);
        BitConverter.GetBytes((uint)root.Size).CopyTo(h, 24);
        BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(h, 28);
        Magic.CopyTo(h, 0x7EC);
        fs.Position = HeaderOffset;
        fs.Write(h);
    }

    private static void WriteDirectory(FileStream fs, Node dir, byte[] buffer, ref long done, Action<string, long>? progress, CancellationToken ct)
    {
        // könyvtártábla
        int tableLen = (int)(NSectors(dir.Size) * Sector);
        var table = new byte[Math.Max(tableLen, Sector)];
        Array.Fill(table, Pad);
        foreach (var n in Prefix(dir.TreeRoot))
        {
            int o = n.TableOffset;
            BitConverter.GetBytes((ushort)(n.Left != null ? n.Left.TableOffset / 4 : 0)).CopyTo(table, o);
            BitConverter.GetBytes((ushort)(n.Right != null ? n.Right.TableOffset / 4 : 0)).CopyTo(table, o + 2);
            BitConverter.GetBytes(n.StartSector).CopyTo(table, o + 4);
            uint size = n.IsDir ? NSectors(n.Size) * Sector : (uint)n.Size;
            BitConverter.GetBytes(size).CopyTo(table, o + 8);
            table[o + 12] = n.IsDir ? AttrDir : AttrArchive;
            table[o + 13] = (byte)n.NameBytes.Length;
            n.NameBytes.CopyTo(table, o + 14);
        }
        fs.Position = (long)dir.StartSector * Sector;
        fs.Write(table, 0, table.Length);

        // fájlok
        foreach (var f in Prefix(dir.TreeRoot).Where(n => !n.IsDir))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(f.SourcePath, done);
            fs.Position = (long)f.StartSector * Sector;
            long left = f.Size;
            using (var src = new FileStream(f.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
            {
                while (left > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int r = src.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (r == 0) throw new IOException($"A fájl rövidebb lett olvasás közben:\n{f.SourcePath}");
                    fs.Write(buffer, 0, r);
                    left -= r;
                    done += r;
                    progress?.Invoke(f.SourcePath, done);
                }
            }
            int pad = (int)((Sector - f.Size % Sector) % Sector);
            if (pad > 0)
            {
                Array.Fill(buffer, Pad, 0, pad);
                fs.Write(buffer, 0, pad);
            }
        }

        // alkönyvtárak
        foreach (var d in Prefix(dir.TreeRoot).Where(n => n.IsDir))
        {
            if (d.Children.Count == 0)
            {
                var empty = new byte[Sector];
                Array.Fill(empty, Pad);
                fs.Position = (long)d.StartSector * Sector;
                fs.Write(empty);
            }
            else WriteDirectory(fs, d, buffer, ref done, progress, ct);
        }
    }
}
