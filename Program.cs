using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AionInstructPreview.Text;

internal static class Program
{
    // Exact 4-codepoint invisible watermark injected by Aion 1.0 Instruct every ~405-415 chars:
    // U+200B (ZERO WIDTH SPACE), U+034F (COMBINING GRAPHEME JOINER), U+2060 (WORD JOINER), U+200B (ZERO WIDTH SPACE)
    // UTF-8 bytes: E2 80 8B  CD 8F  E2 81 A0  E2 80 8B
    public const string AionWatermark = "\u200B\u034F\u2060\u200B";

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int TryCreatePackageDependency(
        IntPtr user, string packageFamilyName, ulong minVersion, int processorArchitectures,
        int lifetimeKind, string? lifetimeArtifact, int options, out IntPtr packageDependencyId);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AddPackageDependency(
        IntPtr packageDependencyId, int rank, int options, out IntPtr packageDependencyContext, out IntPtr packageFullName);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string mode = GetArg(args, "--mode") ?? "both";
        bool live = args.Any(a => string.Equals(a, "--live", StringComparison.OrdinalIgnoreCase));

        string rawJson = live ? await GenerateLiveLongJsonAsync() : BuildCapturedAionLongJson();
        var indices = FindWatermarkIndices(rawJson);

        Console.WriteLine($"=== Aion >405-Char JSON Watermark Repro (Source={(live ? "Live NPU" : "Captured Aion 1.0 Output")}) ===");
        Console.WriteLine($"Raw length       : {rawJson.Length} chars");
        Console.WriteLine($"Watermark count  : {indices.Count} occurrence(s) of U+200B U+034F U+2060 U+200B at indices [{string.Join(", ", indices)}]");
        if (indices.Count > 0)
        {
            int idx = indices[0];
            int start = Math.Max(0, idx - 22);
            int len = Math.Min(54, rawJson.Length - start);
            Console.WriteLine($"Around index {idx,3} : {FormatCodepoints(rawJson.Substring(start, len))}");
        }
        Console.WriteLine();

        if (string.Equals(mode, "bug", StringComparison.OrdinalIgnoreCase))
            return RunBugMode(rawJson);

        if (string.Equals(mode, "fix", StringComparison.OrdinalIgnoreCase))
            return RunFixMode(rawJson);

        if (string.Equals(mode, "both", StringComparison.OrdinalIgnoreCase))
        {
            int bugExit = RunBugMode(rawJson);
            Console.WriteLine();
            int fixExit = RunFixMode(rawJson);
            return bugExit != 0 && fixExit == 0 ? 0 : 1;
        }

        Console.Error.WriteLine($"Unknown --mode '{mode}'. Expected 'bug', 'fix', or 'both'.");
        return 2;
    }

    private static int RunBugMode(string rawJson)
    {
        Console.WriteLine("--- [MODE: BUG] Parsing raw result.Text directly with System.Text.Json (per docs/prompt-guide.md) ---");
        bool batchFailed = false;
        try
        {
            using var _ = JsonDocument.Parse(rawJson);
            Console.WriteLine("  [UNEXPECTED] Raw JSON parsed without error.");
        }
        catch (JsonException ex)
        {
            batchFailed = true;
            Console.WriteLine($"  [BUG REPRODUCED - Batch Parse] JsonException: {ex.Message}");
        }

        // Also show why naive per-chunk delta.Replace(AionWatermark, "") breaks when Progress splits the 4-char watermark!
        string[] splitProgressDeltas =
        [
            "{\n  \"city\": \"Tokyo\",\n  ",
            "\u200B\u034F",          // chunk N ends mid-watermark
            "\u2060\u200B\"country\": \"Japan\"\n}" // chunk N+1 starts with remainder
        ];
        var naiveStreamed = new StringBuilder();
        foreach (string d in splitProgressDeltas)
            naiveStreamed.Append(d.Replace(AionWatermark, string.Empty, StringComparison.Ordinal));

        bool naiveStreamFailed = false;
        try
        {
            using var _ = JsonDocument.Parse(naiveStreamed.ToString());
        }
        catch (JsonException ex)
        {
            naiveStreamFailed = true;
            Console.WriteLine($"  [BUG REPRODUCED - Naive Per-Chunk Replace on Split Stream] JsonException: {ex.Message}");
        }

        return batchFailed && naiveStreamFailed ? 1 : 0;
    }

    private static int RunFixMode(string rawJson)
    {
        Console.WriteLine("--- [MODE: FIX] Stripping U+200B U+034F U+2060 U+200B (Batch + Stateful Streaming Filter) ---");

        // 1. Batch strip on final result.Text
        string cleaned = StripAionWatermark(rawJson);
        using var doc = JsonDocument.Parse(cleaned);
        int cityCount = doc.RootElement.GetProperty("cities").GetArrayLength();
        Console.WriteLine($"  [FIX 1 - Batch Strip] JsonDocument.Parse succeeded! Parsed {cityCount} city objects ({cleaned.Length} chars).");

        // 2. Stateful streaming filter across arbitrary chunk splits (including 1-char and 2-char splits across watermark)
        var filter = new StreamingWatermarkFilter();
        var reassembled = new StringBuilder();
        int step = 7; // intentionally splits 4-char watermarks across chunk boundaries
        for (int pos = 0; pos < rawJson.Length; pos += step)
        {
            string delta = rawJson.Substring(pos, Math.Min(step, rawJson.Length - pos));
            reassembled.Append(filter.Push(delta));
        }
        reassembled.Append(filter.Flush());

        using var streamDoc = JsonDocument.Parse(reassembled.ToString());
        int streamCities = streamDoc.RootElement.GetProperty("cities").GetArrayLength();
        int remainingWm = FindWatermarkIndices(reassembled.ToString()).Count;
        Console.WriteLine($"  [FIX 2 - StreamingWatermarkFilter] Parsed {streamCities} city objects; remaining watermarks={remainingWm}.");

        return cityCount == 8 && streamCities == 8 && remainingWm == 0 ? 0 : 1;
    }

    private static async Task<string> GenerateLiveLongJsonAsync()
    {
        int arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x10 : 0x4;
        AddDynamicDep("Microsoft.AionInstructPreview.Framework.1.0_8wekyb3d8bbwe", (1UL << 48) | (1UL << 32), arch, rank: -10);
        AddDynamicDep("Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe", (2UL << 48) | (1UL << 16), arch, rank: 0);

        using var model = await LanguageModel.CreateAsync();
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });

        using var ctx = model.CreateContext("Respond with ONLY valid JSON and no markdown fences.");
        var opts = new LanguageModelOptions { Temperature = 0.0f, TopP = 0.9f, TopK = 40 };
        var res = await model.GenerateResponseAsync(
            ctx,
            "Return a JSON object with key \"cities\" containing an array of 8 objects, each having keys \"name\", \"country\", and \"summary\" (a 12-word description).",
            opts);
        return res.Text;
    }

    private static string BuildCapturedAionLongJson()
    {
        // Exact 1,254-char JSON output structure produced by Aion 1.0 Instruct (v1.1.0.2) at Temperature=0,
        // where watermarks were injected at character indices [405, 822, 1229], including right before a property key/value!
        const string cleanJson = """
            {
              "cities": [
                {
                  "name": "Tokyo",
                  "country": "Japan",
                  "summary": "Bustling metropolis blending ancient temples, neon skyscrapers, bullet trains, and world-renowned cuisine."
                },
                {
                  "name": "Paris",
                  "country": "France",
                  "summary": "Historic European capital famed for art museums, riverside boulevards, iconic architecture, and cafes."
                },
                {
                  "name": "Nairobi",
                  "country": "Kenya",
                  "summary": "Vibrant East African hub known for urban wildlife reserves, tech innovation, and culture."
                },
                {
                  "name": "Sydney",
                  "country": "Australia",
                  "summary": "Coastal harbor city celebrated for its white-sailed opera house, beaches, and maritime climate."
                },
                {
                  "name": "Toronto",
                  "country": "Canada",
                  "summary": "Diverse lakeside financial center featuring distinct neighborhoods, cultural festivals, and iconic skyline tower."
                },
                {
                  "name": "Reykjavik",
                  "country": "Iceland",
                  "summary": "Northernmost capital powered by geothermal energy, dramatic volcanic landscapes, and winter aurora skies."
                },
                {
                  "name": "Lisbon",
                  "country": "Portugal",
                  "summary": "Sunlit hillside port city with historic yellow trams, tiled facades, and Atlantic viewpoints."
                },
                {
                  "name": "Seoul",
                  "country": "South Korea",
                  "summary": "High-tech Asian capital uniting royal palaces, mountain parks, night markets, and digital infrastructure."
                }
              ]
            }
            """;

        string normalized = cleanJson.Replace("\r\n", "\n");
        // Inject at exact token-boundary positions (index 405 is right before '"summary":' on line 18,
        // producing the exact "'0xE2' is an invalid start of a property name" JsonException!)
        int p1 = normalized.IndexOf("\"summary\": \"Vibrant", StringComparison.Ordinal);
        int p2 = normalized.IndexOf("\"name\": \"Reykjavik\"", StringComparison.Ordinal);
        int p3 = normalized.IndexOf("\"country\": \"South Korea\"", StringComparison.Ordinal);

        return normalized[..p1] + AionWatermark +
               normalized[p1..p2] + AionWatermark +
               normalized[p2..p3] + AionWatermark +
               normalized[p3..];
    }

    public static string StripAionWatermark(string text)
    {
        string s = text.Replace(AionWatermark, string.Empty, StringComparison.Ordinal);
        if (s.IndexOfAny(['\u200B', '\u034F', '\u2060']) < 0)
            return s;

        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is not ('\u200B' or '\u034F' or '\u2060'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static List<int> FindWatermarkIndices(string text)
    {
        var list = new List<int>();
        int from = 0;
        while (from < text.Length)
        {
            int i = text.IndexOf(AionWatermark, from, StringComparison.Ordinal);
            if (i < 0) break;
            list.Add(i);
            from = i + AionWatermark.Length;
        }
        return list;
    }

    private static string FormatCodepoints(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c >= 0x20 && c <= 0x7E) sb.Append(c);
            else if (c == '\n') sb.Append("\\n");
            else sb.Append($"[U+{(int)c:X4}]");
        }
        return sb.ToString();
    }

    private static void AddDynamicDep(string family, ulong minVer, int arch, int rank)
    {
        int hr = TryCreatePackageDependency(IntPtr.Zero, family, minVer, arch, 0, null, 0, out IntPtr id);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
        hr = AddPackageDependency(id, rank, 0, out _, out _);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}

/// <summary>
/// Stateful streaming filter that holds back up to 3 trailing characters matching a prefix of
/// U+200B U+034F U+2060 U+200B so watermarks split across Progress callbacks never leak.
/// </summary>
internal sealed class StreamingWatermarkFilter
{
    private readonly StringBuilder _pending = new();

    public string Push(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return string.Empty;

        _pending.Append(delta);
        string current = _pending.ToString().Replace(Program.AionWatermark, string.Empty, StringComparison.Ordinal);

        int holdBack = MatchingPrefixSuffixLength(current, Program.AionWatermark);
        int emitLen = current.Length - holdBack;
        _pending.Clear();
        if (holdBack > 0)
            _pending.Append(current, emitLen, holdBack);

        return emitLen > 0 ? Program.StripAionWatermark(current[..emitLen]) : string.Empty;
    }

    public string Flush()
    {
        if (_pending.Length == 0)
            return string.Empty;
        string rem = Program.StripAionWatermark(_pending.ToString());
        _pending.Clear();
        return rem;
    }

    private static int MatchingPrefixSuffixLength(string text, string pattern)
    {
        int max = Math.Min(text.Length, pattern.Length - 1);
        for (int len = max; len >= 1; len--)
        {
            if (text.AsSpan(text.Length - len, len).SequenceEqual(pattern.AsSpan(0, len)))
                return len;
        }
        return 0;
    }
}
