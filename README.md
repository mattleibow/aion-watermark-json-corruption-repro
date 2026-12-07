# Aion Invisible Watermark (`U+200B U+034F U+2060 U+200B`) Corrupts >405-Char JSON Output

Minimal standalone C# console repro demonstrating how Aion 1.0 Instruct's periodic EU AI Act invisible watermark (**`U+200B U+034F U+2060 U+200B`**, UTF-8 `E2 80 8B CD 8F E2 81 A0 E2 80 8B`) is injected every ~`405–415` characters mid-stream — including outside JSON string literals right before property keys and values — causing `System.Text.Json.JsonDocument.Parse` to fail 100% of the time on JSON responses longer than ~405 characters unless explicitly stripped.

## Root Cause

1. `docs/prompt-guide.md` recommends JSON output contracts (`Respond with only a JSON array...`), and `README.md` notes only that the invisible watermark *"may become visible when model output is pasted into certain applications"*.
2. On outputs shorter than ~400 characters, `0` watermarks are emitted, so short smoke tests pass.
3. Once output exceeds ~405 characters, Aion injects `U+200B U+034F U+2060 U+200B` every ~`405–415` characters (e.g. indices `[405, 822, 1229]` on a 1,254-char JSON response, and `[405, 816, 1222]` on a 1,233-char JSON response).
4. Because RFC 8259 allows only `0x20`, `0x09`, `0x0A`, and `0x0D` as JSON whitespace between tokens, `U+200B` (`0xE2 0x80 0x8B`) outside a string literal throws:
   ```text
   System.Text.Json.JsonReaderException: '0xE2' is an invalid start of a property name. Expected a '"'.
   ```
   (and inside string literals, it silently mutates identifiers, enum names, and keys!).
5. In streaming (`IAsyncOperationWithProgress<LanguageModelResponseResult, string>`), naive per-chunk `delta.Replace("\u200B\u034F\u2060\u200B", "")` also fails whenever the 4-character sequence straddles two `Progress` chunks.

## Fix Demonstrated (`-Mode Fix`)

1. **Batch**: Strip `U+200B U+034F U+2060 U+200B` (and standalone `U+200B`/`U+034F`/`U+2060`) before `JsonDocument.Parse` / `JsonSerializer.Deserialize`.
2. **Streaming**: Use `StreamingWatermarkFilter` (stateful 3-character prefix holdback across `op.Progress` chunks) so split watermarks never leak to downstream consumers.
3. **SDK recommendation**: Document this explicitly in `docs/prompt-guide.md` & `README.md`, and ensure any future `GenerateStructuredJsonResponseAsync` API never injects non-whitespace format codepoints outside JSON string literals (or inside constrained enum/key tokens).

## Steps to Run

```powershell
# Offline deterministic reproduction + fix verification (runs in <1s, no NPU needed)
.\Run.ps1 -Mode Both

# Or run each mode separately:
.\Run.ps1 -Mode Bug    # Reproduces JsonException ('0xE2' is an invalid start of a property name)
.\Run.ps1 -Mode Fix    # Batch + stateful streaming filter both parse cleanly

# Optional: generate fresh >1,200-char JSON live on NPU
.\Run.ps1 -Mode Both -Live
```
