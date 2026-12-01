using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using RapidOcrNet;
using SkiaSharp;

const int ImageLimit = 10 * 1024 * 1024;
const int BodyLimit = 14 * 1024 * 1024;
var port = 17400;
if (args.Length != 0 && (args.Length != 2 || args[0] != "--port" ||
    !int.TryParse(args[1], out port) || port is < 1024 or > 65535))
{
    Console.Error.WriteLine("Usage: shizibao.exe [--port 17400]");
    return 2;
}

var root = AppContext.BaseDirectory;
string Model(string family, string file) => Path.Combine(root, "models", family, file);
var models = RapidOcrModelSet.PPOCRv6Tiny with
{
    DetModelPath = Model("v6", "PP-OCRv6_det_tiny.onnx"),
    ClsModelPath = Model("v5", "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
    RecModelPath = Model("v6", "PP-OCRv6_rec_tiny.onnx"),
    KeysPath = Model("v6", "ppocrv6_tiny_dict.txt")
};

using var engine = new RapidOcr();
var options = RapidOcrOptions.PPOCRv6 with { DoAngle = false, MaxSideLen = 1600 };
try
{
    using var sessions = RapidOcr.GetDefaultSessionOptions(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    sessions.EnableCpuMemArena = false;
    sessions.EnableMemoryPattern = false;
    engine.InitModels(models, sessions);
    var warm = Stopwatch.StartNew();
    using var sample = new SKBitmap(640, 240);
    using var canvas = new SKCanvas(sample);
    using var typeface = SKTypeface.FromFamilyName("Segoe UI");
    using var font = new SKFont(typeface, 42);
    using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
    canvas.Clear(SKColors.White);
    canvas.DrawText("Local OCR warmup", 32, 115, SKTextAlign.Left, font, ink);
    canvas.Flush();
    var check = engine.Detect(sample, options);
    if (string.IsNullOrWhiteSpace(check.StrRes)) throw new InvalidOperationException("Warmup did not reach text recognition.");
    Console.WriteLine($"PP-OCRv6 Tiny CPU ready (warmup {warm.ElapsedMilliseconds} ms)");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"OCR initialization failed: {ex.Message}");
    return 1;
}

using var slot = new SemaphoreSlim(1);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = root });
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenLocalhost(port);
    k.Limits.MaxRequestBodySize = BodyLimit;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
});
var app = builder.Build();
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host;
    var origin = ctx.Request.Headers.Origin.ToString();
    var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
    var loopback = host.Host is "127.0.0.1" or "[::1]" || host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    if (!loopback || (origin.Length > 0 && !origin.Equals("http://" + host.Value, StringComparison.OrdinalIgnoreCase))
        || fetchSite is "cross-site" or "same-site")
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    ctx.Response.Headers.CacheControl = "no-store";
    await next();
});
using var page = Assembly.GetExecutingAssembly().GetManifestResourceStream("Shizibao.Index")!;
using var pageReader = new StreamReader(page);
var html = await pageReader.ReadToEndAsync();
app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));
app.MapGet("/index.html", () => Results.Content(html, "text/html; charset=utf-8"));
app.MapGet("/health", () => Results.Json(new { ok = true, provider = "CPU", model = "PP-OCRv6 Tiny", version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion }));
app.MapPost("/ocr", async Task<IResult> (HttpContext ctx) =>
{
    if (!await slot.WaitAsync(0, ctx.RequestAborted))
        return Error(429, "busy", "Try again after the current OCR request finishes.");

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
    timeout.CancelAfter(TimeSpan.FromSeconds(30));
    var ct = timeout.Token;
    var sw = Stopwatch.StartNew();
    try
    {
        byte[] bytes;
        var request = ctx.Request;
        var type = request.ContentType;
        if (MediaTypeHeaderValue.TryParse(type, out var header) &&
            string.Equals(header.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = HeaderUtilities.RemoveQuotes(header.Boundary).Value;
            if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128)
                return Error(400, "invalid_multipart", "Missing or invalid multipart boundary.");
            var reader = new MultipartReader(boundary, request.Body);
            var part = await reader.ReadNextSectionAsync(ct);
            if (part is null || !ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition() || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "image")
                return Error(400, "missing_image", "Expected exactly one file field named image.");
            bytes = await ReadLimit(part.Body, ImageLimit, ct);
            if (await reader.ReadNextSectionAsync(ct) is not null)
                return Error(400, "invalid_multipart", "Expected only the image field.");
        }
        else if (request.HasJsonContentType())
        {
            var json = await ReadLimit(request.Body, BodyLimit, ct);
            var input = JsonSerializer.Deserialize<OcrRequest>(json);
            if (string.IsNullOrWhiteSpace(input?.ImageBase64))
                return Error(400, "missing_image", "Expected image_base64.");
            var value = input.ImageBase64;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = value.IndexOf(',');
                if (comma < 0 || !value.AsSpan(0, comma).StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                    || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    return Error(400, "invalid_base64", "Expected an image Base64 data URL.");
                value = value[(comma + 1)..];
            }
            if (value.Length > ((ImageLimit + 2) / 3) * 4) throw new InputTooLargeException();
            bytes = Convert.FromBase64String(value);
            if (bytes.Length > ImageLimit) throw new InputTooLargeException();
        }
        else if (header?.MediaType.Value?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
                 || header?.MediaType.Value == "application/octet-stream")
            bytes = await ReadLimit(request.Body, ImageLimit, ct);
        else return Error(415, "unsupported_content_type", "Use multipart/form-data, application/json, or image bytes.");

        if (bytes.Length == 0) return Error(400, "invalid_image", "The image is empty.");
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return Error(400, "invalid_image", "Cannot read this image.");
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            return Error(415, "unsupported_image", "Use PNG, JPEG or WebP.");
        var w = codec.Info.Width;
        var h = codec.Info.Height;
        if (w < 1 || h < 1 || w > 8192 || h > 8192 || (long)w * h > 20_000_000)
            return Error(413, "image_too_large", "Maximum 8192 pixels per side and 20 megapixels.");
        using var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            return Error(400, "invalid_image", "Image is truncated or cannot be decoded.");

        // Composite transparency against white before the detector sees the pixels.
        using var flattened = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(flattened))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0);
            canvas.Flush();
        }
        var result = await engine.DetectAsync(flattened, options, cancellationToken: ct);
        var lines = result.TextBlocks.Where(b => !string.IsNullOrWhiteSpace(b.Text) && b.BoxPoints.Length == 4)
            .Select(b => new {
                text = b.Text,
                score = b.CharScores is { Length: > 0 } s ? (double?)Math.Round(s.Average(), 4) : null,
                polygon = b.BoxPoints.Select(p => new { x = Math.Clamp((int)p.X, 0, w - 1), y = Math.Clamp((int)p.Y, 0, h - 1) }).ToArray()
            }).ToArray();
        return Results.Json(new { ok = true, width = w, height = h, text = string.Join("\n", lines.Select(l => l.text)), lines, elapsed_ms = sw.ElapsedMilliseconds });
    }
    catch (InputTooLargeException) { return Error(413, "image_too_large", "Maximum 10 MiB image."); }
    catch (BadHttpRequestException ex) { return Error(ex.StatusCode, "invalid_request", "Request body rejected."); }
    catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
    { return Error(400, "invalid_input", "Invalid JSON, Base64 or multipart body."); }
    catch (OperationCanceledException) { return Error(408, "timeout", "OCR request cancelled or timed out."); }
    catch (Exception ex)
    {
        app.Logger.LogError("OCR failed: {ExceptionType}", ex.GetType().Name);
        return Error(500, "ocr_failed", "OCR processing failed.");
    }
    finally { slot.Release(); }
});
await app.RunAsync();
return 0;

static IResult Error(int status, string code, string message) =>
    Results.Json(new { ok = false, code, message }, statusCode: status);

static async Task<byte[]> ReadLimit(Stream input, int max, CancellationToken ct)
{
    using var buffer = new MemoryStream();
    var chunk = new byte[65536];
    int n;
    while ((n = await input.ReadAsync(chunk.AsMemory(), ct)) > 0)
    {
        if (buffer.Length + n > max) throw new InputTooLargeException();
        buffer.Write(chunk, 0, n);
    }
    return buffer.ToArray();
}

internal sealed record OcrRequest([property: JsonPropertyName("image_base64")] string? ImageBase64);
internal sealed class InputTooLargeException : Exception;
