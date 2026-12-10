using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DualDeckCommander;

internal enum DownloadStatus { Queued, Connecting, Downloading, Paused, Completed, Error, Verifying }

/// <summary>Egy letöltés darabja (Range kérés). A <see cref="Done"/> a kezdettől letöltött bájtok száma.</summary>
internal sealed class DownloadSegment
{
    public long Start { get; set; }
    /// <summary>Utolsó bájt (bezárólag); -1 = ismeretlen hossz, a végéig.</summary>
    public long End { get; set; }
    public long Done;
    [JsonPropertyName("Done")] public long DoneJson { get => Interlocked.Read(ref Done); set => Done = value; }
    [JsonIgnore] public long Length => End < 0 ? -1 : End - Start + 1;
    [JsonIgnore] public bool Finished => End >= 0 && Interlocked.Read(ref Done) >= Length;
}

/// <summary>Egy letöltés: adatai, állapota és a darabok haladása. Mentésre kerül (JSON).</summary>
internal sealed class DownloadItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    /// <summary>A link #… része – sok tárhely ide írja a fájl nevét.</summary>
    public string Directory { get; set; } = "";
    public string FileName { get; set; } = "";
    public long TotalSize { get; set; } = -1;
    public bool AcceptRanges { get; set; }
    public List<DownloadSegment> Segments { get; set; } = new();
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string? Error { get; set; }
    public string? ExpectedSha256 { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    public DateTime? Finished { get; set; }
    /// <summary>Kilépéskor futott – a következő indításkor (beállítástól függően) magától folytatódik.</summary>
    public bool InterruptedByExit { get; set; }
    /// <summary>A fájlnevet a felhasználó adta meg – a szerver válasza ne írja felül.</summary>
    public bool FileNameFixed { get; set; }

    [JsonIgnore] public string FullPath => Path.Combine(Directory, FileName);
    [JsonIgnore] public string PartPath => FullPath + ".ddcpart";
    [JsonIgnore] public long Downloaded => Status == DownloadStatus.Completed && TotalSize >= 0
        ? TotalSize : Segments.Sum(s => Interlocked.Read(ref s.Done));
    [JsonIgnore] public double Speed { get; set; }
    [JsonIgnore] internal CancellationTokenSource? Cts;
    [JsonIgnore] internal long LastSampleBytes;
    [JsonIgnore] internal long LastSampleTicks;
    [JsonIgnore] public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying;
}

/// <summary>Globális sebességkorlát (bájt/mp, 0 = korlátlan) – minden szál ezen osztozik.</summary>
internal sealed class RateLimiter
{
    private readonly object _lock = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _allowance;
    private double _last;
    public long BytesPerSecond { get; set; }

    public async Task WaitAsync(int bytes, CancellationToken ct)
    {
        long rate = BytesPerSecond;
        if (rate <= 0) return;
        double wait;
        lock (_lock)
        {
            double now = _sw.Elapsed.TotalSeconds;
            // legfeljebb 0,25 mp-nyi „tartalék” gyűlhet össze, így nincs nagy kezdő löket
            _allowance = Math.Min(rate * 0.25, _allowance + (now - _last) * rate);
            _last = now;
            _allowance -= bytes;
            wait = _allowance < 0 ? -_allowance / rate : 0;
        }
        if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 5)), ct);
    }
}

/// <summary>
/// Letöltéskezelő motor: sor, egyidejű letöltések, darabolt (többszálú) letöltés HTTP Range kérésekkel,
/// folytatás újraindítás után, automatikus újrapróbálás, sebességkorlát. Felülettől független.
/// </summary>
internal sealed class DownloadEngine : IDisposable
{
    private const long MinSegmentSize = 1L << 20;   // 1 MB alatt nem érdemes darabolni
    private const int BufferSize = 1 << 16;
    private const int MaxRetries = 6;

    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly string? _statePath;
    private readonly System.Threading.Timer _saveTimer;
    private bool _dirty;

    public List<DownloadItem> Items { get; } = new();
    public RateLimiter Limiter { get; } = new();
    public int MaxConcurrent { get; set; } = 3;
    public int SegmentsPerFile { get; set; } = 8;

    /// <summary>Állapotváltozás (szálfüggetlen – a felület maga hívja át a saját szálára).</summary>
    public event Action<DownloadItem>? ItemChanged;
    public event Action<DownloadItem>? ItemCompleted;

    public DownloadEngine(string? statePath)
    {
        _statePath = statePath;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        Load();
        _saveTimer = new System.Threading.Timer(_ => { if (_dirty) Save(); }, null, 3000, 3000);
    }

    public static string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DualDeckCommander/1.0";

    // =========================================================================
    //  Sor kezelése
    // =========================================================================

    public DownloadItem Add(string url, string directory, string? fileName = null, string? sha256 = null, bool start = true)
    {
        var item = new DownloadItem
        {
            Url = url.Trim(),
            Directory = directory,
            FileName = SanitizeFileName(fileName ?? GuessFileName(new Uri(url.Trim()))),
            FileNameFixed = !string.IsNullOrWhiteSpace(fileName),
            ExpectedSha256 = string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim().ToLowerInvariant(),
            Status = start ? DownloadStatus.Queued : DownloadStatus.Paused,
        };
        lock (_lock) Items.Add(item);
        MarkDirty();
        ItemChanged?.Invoke(item);
        Pump();
        return item;
    }

    public void Resume(DownloadItem item)
    {
        if (item.IsActive || item.Status == DownloadStatus.Completed) return;
        item.Status = DownloadStatus.Queued;
        item.Error = null;
        item.InterruptedByExit = false;
        MarkDirty();
        ItemChanged?.Invoke(item);
        Pump();
    }

    public void Pause(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Queued) { item.Status = DownloadStatus.Paused; ItemChanged?.Invoke(item); MarkDirty(); }
        else if (item.IsActive) item.Cts?.Cancel();
    }

    public void PauseAll() { foreach (var i in Snapshot()) Pause(i); }
    public void ResumeAll() { foreach (var i in Snapshot().Where(i => i.Status is DownloadStatus.Paused or DownloadStatus.Error)) Resume(i); }

    /// <summary>Eltávolítás a listából; <paramref name="deleteFiles"/> esetén a (rész)fájlt is törli.</summary>
    public async Task RemoveAsync(DownloadItem item, bool deleteFiles)
    {
        lock (_lock) Items.Remove(item);
        var cts = item.Cts;
        if (cts != null)
        {
            cts.Cancel();
            for (int i = 0; i < 50 && item.IsActive; i++) await Task.Delay(100);
        }
        try { if (File.Exists(item.PartPath)) File.Delete(item.PartPath); } catch { }
        if (deleteFiles) try { if (File.Exists(item.FullPath) && item.Status == DownloadStatus.Completed) File.Delete(item.FullPath); } catch { }
        MarkDirty();
        Save();
        Pump();
    }

    /// <summary>Elölről kezdi (a részfájl törlésével).</summary>
    public void Restart(DownloadItem item)
    {
        if (item.IsActive) return;
        try { if (File.Exists(item.PartPath)) File.Delete(item.PartPath); } catch { }
        item.Segments.Clear();
        item.TotalSize = -1;
        Resume(item);
    }

    public List<DownloadItem> Snapshot() { lock (_lock) return Items.ToList(); }

    /// <summary>Annyi letöltést indít, amennyi a korlátba belefér.</summary>
    public void Pump()
    {
        lock (_lock)
        {
            int running = Items.Count(i => i.IsActive);
            foreach (var item in Items)
            {
                if (running >= Math.Max(1, MaxConcurrent)) break;
                if (item.Status != DownloadStatus.Queued) continue;
                item.Status = DownloadStatus.Connecting;
                item.Cts = new CancellationTokenSource();
                running++;
                var cts = item.Cts;
                _ = Task.Run(() => RunAsync(item, cts.Token));
            }
        }
    }

    /// <summary>Sebesség mintavétel (a felület hívja kb. fél másodpercenként).</summary>
    public void SampleSpeeds()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var i in Snapshot())
        {
            long bytes = i.Downloaded;
            if (i.Status != DownloadStatus.Downloading) { i.Speed = 0; i.LastSampleBytes = bytes; i.LastSampleTicks = now; continue; }
            if (i.LastSampleTicks != 0)
            {
                double dt = (now - i.LastSampleTicks) / (double)Stopwatch.Frequency;
                if (dt > 0.05)
                {
                    double inst = Math.Max(0, (bytes - i.LastSampleBytes) / dt);
                    i.Speed = i.Speed <= 0 ? inst : i.Speed * 0.7 + inst * 0.3;
                }
            }
            i.LastSampleBytes = bytes;
            i.LastSampleTicks = now;
        }
    }

    // =========================================================================
    //  Egy letöltés
    // =========================================================================

    private async Task RunAsync(DownloadItem item, CancellationToken ct)
    {
        try
        {
            System.IO.Directory.CreateDirectory(item.Directory);
            bool fresh = item.Segments.Count == 0 || !File.Exists(item.PartPath);
            if (fresh || item.TotalSize < 0 || !item.AcceptRanges)
                await ProbeAsync(item, ct);

            item.Status = DownloadStatus.Downloading;
            ItemChanged?.Invoke(item);

            using (var fs = new FileStream(item.PartPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.Asynchronous))
            {
                if (item.TotalSize > 0 && fs.Length != item.TotalSize) fs.SetLength(item.TotalSize);
            }

            // ha egy darab véglegesen hibára fut, a többit is leállítjuk
            using (var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                async Task Guarded(DownloadSegment seg)
                {
                    try { await RunSegmentAsync(item, seg, segCts.Token); }
                    catch (Exception e) when (e is not OperationCanceledException) { segCts.Cancel(); throw; }
                }
                var tasks = item.Segments.Where(s => !s.Finished).Select(Guarded).ToList();
                try { await Task.WhenAll(tasks); }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    var real = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!)
                                    .FirstOrDefault(e => e is not OperationCanceledException);
                    if (real != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(real);
                    throw;
                }
            }
            ct.ThrowIfCancellationRequested();

            // ismeretlen hossz: a ténylegesen letöltött méret a végleges
            if (item.TotalSize < 0) item.TotalSize = item.Segments.Sum(s => s.Done);

            if (item.ExpectedSha256 != null)
            {
                item.Status = DownloadStatus.Verifying;
                ItemChanged?.Invoke(item);
                string got = await HashFileAsync(item.PartPath, ct);
                if (!string.Equals(got, item.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new DownloadException($"Az ellenőrzőkód (SHA-256) nem egyezik.\nVárt: {item.ExpectedSha256}\nKapott: {got}");
            }

            string final = UniquePath(item.FullPath);
            File.Move(item.PartPath, final);
            item.FileName = Path.GetFileName(final);
            item.Status = DownloadStatus.Completed;
            item.Finished = DateTime.Now;
            item.Speed = 0;
            MarkDirty();
            ItemChanged?.Invoke(item);
            ItemCompleted?.Invoke(item);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Status = DownloadStatus.Paused;
            item.Speed = 0;
            ItemChanged?.Invoke(item);
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Error;
            item.Error = ex is DownloadException ? ex.Message : Describe(ex);
            item.Speed = 0;
            ItemChanged?.Invoke(item);
        }
        finally
        {
            item.Cts = null;
            MarkDirty();
            Pump();
        }
    }

    /// <summary>Első kapcsolat: méret, darabolhatóság, fájlnév, és hogy tényleg fájl-e (nem weboldal).</summary>
    private async Task ProbeAsync(DownloadItem item, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
        req.Headers.Range = new RangeHeaderValue(0, null);
        using var resp = await SendAsync(req, ct);

        var ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
            ctype.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase))
            throw new DownloadException(
                "A link egy weboldalra mutat, nem közvetlenül egy fájlra.\n" +
                "Nyisd meg a böngészőben, és ott indítsd a letöltést, vagy add meg a fájl közvetlen címét.");

        long total = -1;
        bool ranges = false;
        if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.Length is long len)
        {
            total = len;
            ranges = true;
        }
        else if (resp.Content.Headers.ContentLength is long cl)
        {
            total = cl;
        }

        // fájlnév a szerver válaszából, ha a felhasználó nem adott meg sajátot
        if (!item.FileNameFixed)
        {
            var cd = resp.Content.Headers.ContentDisposition;
            string? name = cd?.FileNameStar ?? cd?.FileName?.Trim('"');
            if (string.IsNullOrWhiteSpace(name) && resp.RequestMessage?.RequestUri is Uri final && final != new Uri(item.Url))
            {
                var fromRedirect = NameFromPath(final);
                if (fromRedirect != null && GuessFileName(new Uri(item.Url)) == "letoltes") name = fromRedirect;
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                // részfájl átnevezése, ha a név menet közben derült ki
                string newName = SanitizeFileName(name);
                if (newName != item.FileName)
                {
                    string oldPart = item.PartPath;
                    item.FileName = newName;
                    try { if (File.Exists(oldPart) && !File.Exists(item.PartPath)) File.Move(oldPart, item.PartPath); } catch { }
                }
            }
        }

        bool same = item.TotalSize == total && item.AcceptRanges == ranges && ranges && item.Segments.Count > 0 && File.Exists(item.PartPath);
        item.TotalSize = total;
        item.AcceptRanges = ranges;
        if (same) return;   // folytatás: a darabok érvényesek

        // új felosztás
        item.Segments.Clear();
        if (ranges && total > 0)
        {
            int n = (int)Math.Clamp(total / MinSegmentSize, 1, Math.Max(1, SegmentsPerFile));
            long size = total / n;
            for (int i = 0; i < n; i++)
            {
                long start = i * size;
                long end = i == n - 1 ? total - 1 : start + size - 1;
                item.Segments.Add(new DownloadSegment { Start = start, End = end });
            }
        }
        else
        {
            // nincs Range-támogatás: egy szál, folytatni nem lehet → mindig elölről
            item.Segments.Add(new DownloadSegment { Start = 0, End = total > 0 ? total - 1 : -1 });
        }
        try { if (File.Exists(item.PartPath)) File.Delete(item.PartPath); } catch { }
        MarkDirty();
    }

    private async Task RunSegmentAsync(DownloadItem item, DownloadSegment seg, CancellationToken ct)
    {
        int attempt = 0;
        var buffer = new byte[BufferSize];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!item.AcceptRanges) Interlocked.Exchange(ref seg.Done, 0);
                long from = seg.Start + Interlocked.Read(ref seg.Done);
                if (seg.End >= 0 && from > seg.End) return;

                using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                if (item.AcceptRanges) req.Headers.Range = new RangeHeaderValue(from, seg.End >= 0 ? seg.End : null);
                using var resp = await SendAsync(req, ct);
                if (item.AcceptRanges && resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new DownloadException("A szerver már nem támogatja a folytatást. Indítsd újra elölről.");

                await using var net = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(item.PartPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.Asynchronous);
                fs.Position = from;

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    int want = buffer.Length;
                    if (seg.End >= 0) want = (int)Math.Min(want, seg.End - (seg.Start + Interlocked.Read(ref seg.Done)) + 1);
                    if (want <= 0) return;

                    idle.CancelAfter(TimeSpan.FromSeconds(45)); // ennyi ideig adat nélkül → újrakapcsolódás
                    int r;
                    try { r = await net.ReadAsync(buffer.AsMemory(0, want), idle.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new IOException("A szerver nem küld adatot (időtúllépés)."); }

                    if (r == 0)
                    {
                        if (seg.End < 0 || seg.Finished) return;
                        throw new IOException("A kapcsolat idő előtt megszakadt.");
                    }
                    await fs.WriteAsync(buffer.AsMemory(0, r), ct);
                    Interlocked.Add(ref seg.Done, r);
                    attempt = 0;
                    await Limiter.WaitAsync(r, ct);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
            {
                if (++attempt > MaxRetries) throw;
                MarkDirty();
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(attempt, 4))), ct);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.IsSuccessStatusCode) return resp;
        int code = (int)resp.StatusCode;
        resp.Dispose();
        string msg = code switch
        {
            401 or 403 => "A szerver megtagadta a hozzáférést (bejelentkezés vagy engedély kell).",
            404 or 410 => "A fájl nem található ezen a címen (a link lejárt vagy hibás).",
            416 => "A szerver nem tudja folytatni ezt a letöltést.",
            429 => "Túl sok kérés – a szerver ideiglenesen korlátoz.",
            >= 500 => $"Kiszolgálóhiba ({code}).",
            _ => $"HTTP-hiba: {code}.",
        };
        if (code is 429 or >= 500) throw new HttpRequestException(msg); // ezeket újrapróbáljuk
        throw new DownloadException(msg);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException h when h.InnerException is System.Net.Sockets.SocketException => "Nem sikerült kapcsolódni a szerverhez.",
        HttpRequestException h => h.Message,
        UnauthorizedAccessException => "Nincs írási jog a célmappában.",
        IOException io when io.HResult == unchecked((int)0x80070070) => "Betelt a célmeghajtó.",
        _ => ex.Message,
    };

    // =========================================================================
    //  Fájlnevek, URL-ek
    // =========================================================================

    private static readonly Regex UrlRegex = new(@"(?:https?|ftp)://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>URL-ek kiszedése tetszőleges szövegből (pl. weboldalról másolt lista), ismétlődés nélkül.</summary>
    public static List<string> ExtractUrls(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (Match m in UrlRegex.Matches(text))
        {
            string u = m.Value.TrimEnd('.', ',', ';', ')', ']', '}');
            if (u.StartsWith("ftp", StringComparison.OrdinalIgnoreCase)) continue; // csak HTTP(S)
            if (Uri.TryCreate(u, UriKind.Absolute, out _) && seen.Add(u)) list.Add(u);
        }
        return list;
    }

    /// <summary>Fájlnév kitalálása: a link #része (ha fájlnévnek látszik), különben az útvonal vége.</summary>
    public static string GuessFileName(Uri uri)
    {
        string frag = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        if (LooksLikeFileName(frag)) return frag;
        return NameFromPath(uri) ?? "letoltes";
    }

    private static string? NameFromPath(Uri uri)
    {
        string last = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return LooksLikeFileName(last) ? last : last.Length > 0 && last.Length < 120 ? last : null;
    }

    private static bool LooksLikeFileName(string s) =>
        s.Length is > 2 and < 250 && Regex.IsMatch(s, @"\.[A-Za-z0-9]{1,8}$") && !s.Contains('/') && !s.Contains('=');

    public static string SanitizeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '|', '?', '*', '\\', '/' }).ToHashSet();
        var chars = name.Select(c => bad.Contains(c) || c < 32 ? '_' : c).ToArray();
        string s = new string(chars).Trim().TrimEnd('.', ' ');
        if (s.Length == 0) s = "letoltes";
        if (s.Length > 200) s = s[..150] + s[^Math.Min(40, s.Length - 150)..];
        return s;
    }

    /// <summary>Ha a cél már létezik: „név (1).ext”, „név (2).ext” …</summary>
    public static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    // =========================================================================
    //  Mentés / betöltés
    // =========================================================================

    private void MarkDirty() => _dirty = true;

    public void Save()
    {
        if (_statePath == null) return;
        _dirty = false;
        try
        {
            List<DownloadItem> copy;
            lock (_lock) copy = Items.ToList();
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            string tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(copy, JsonOpts));
            File.Move(tmp, _statePath, true);
        }
        catch { _dirty = true; }
    }

    private void Load()
    {
        if (_statePath == null || !File.Exists(_statePath)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<DownloadItem>>(File.ReadAllText(_statePath), JsonOpts);
            if (list == null) return;
            foreach (var i in list)
            {
                // a futó letöltések szüneteltetve jönnek vissza; a felhasználó dönt a folytatásról
                if (i.Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying)
                    i.Status = DownloadStatus.Paused;
                if (i.Status != DownloadStatus.Completed && !File.Exists(i.PartPath)) i.Segments.Clear();
            }
            Items.AddRange(list);
        }
        catch { /* sérült állapotfájl – üres lista */ }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Kilépéskor: a futó letöltések megállítása és az állapot mentése.</summary>
    public void Shutdown()
    {
        foreach (var i in Snapshot())
        {
            if (i.IsActive || i.Status == DownloadStatus.Queued) i.InterruptedByExit = true;
            if (i.Status == DownloadStatus.Queued) i.Status = DownloadStatus.Paused;
            i.Cts?.Cancel();
        }
        for (int n = 0; n < 30 && Snapshot().Any(i => i.IsActive); n++) Thread.Sleep(100);
        Save();
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        _http.Dispose();
    }
}

internal sealed class DownloadException : Exception
{
    public DownloadException(string message) : base(message) { }
}
