using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Runtime;
namespace Solo.DesignDocs.Drawing;

/// <summary>A sketch as <c>server/sketch.js</c> reads it out of its document.</summary>
internal sealed record SketchPage(int Width, int Height, string Pattern, IReadOnlyList<SketchStroke> Strokes, IReadOnlyList<SketchText> Texts);

/// <param name="Ink">0 erases; the others are the colours of <see cref="SketchPainter"/>.</param>
/// <param name="Peak">The width a full press reaches.</param>
/// <param name="Points">Three to a point: x, y and pressure. One that can't be drawn has no x.</param>
internal sealed record SketchStroke(int Ink, int Width, int Peak, bool Mouse, int Seed, double?[] Points);
internal sealed record SketchText(string Text, IReadOnlyList<SketchRun> Runs);
internal sealed record SketchRun(string Text, double X, double Y, double Width, double Size, bool Bold, bool Underline, int Ink);

/// <summary>There is more in a sketch than is worth drawing here, by accident or by design.</summary>
internal sealed class SketchTooLargeException(Exception? inner = null) : Exception("This sketch is too large to draw.", inner);

/// <summary>What is in a sketch isn't what the editor puts there. The server stores what it is sent unread.</summary>
internal sealed class SketchDamagedException(Exception inner) : Exception("This sketch can't be read.", inner);

/// <summary>
/// Reads a sketch's document with the client's own code: yjs, and the rules for what a cut and moved
/// stroke becomes. The server otherwise only passes updates along and never looks inside one.
/// </summary>
internal static class SketchReader
{
    private static readonly Lazy<Prepared<Acornima.Ast.Script>> Script = new(() =>
        Engine.PrepareScript(System.Text.Encoding.UTF8.GetString(Resource("sketch.js"))));

    /// <summary>All it may allocate from start to end, most of it long let go of. A page of 400 long strokes takes a third.</summary>
    private const long MostAllocated = 1_000_000_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="updates">The document's updates, as they are stored.</param>
    /// <param name="time">What it may take. Members write these documents, and one could be made to take forever.</param>
    public static SketchPage Read(IReadOnlyList<byte[]> updates, string pageSize, string orientation, string pattern, TimeSpan time, CancellationToken ct)
    {
        // Nothing of .NET is given to it but the font's measure.
        using var engine = new Engine(o =>
        {
            o.TimeoutInterval(time).LimitMemory(MostAllocated).LimitRecursion(2_000).CancellationToken(ct);
            // A sketch can be made to call itself without end, and a stack that runs out ends the whole
            // server: nothing can catch that. How deep is too deep depends on the thread, so this looks.
            o.Constraints.StackOverflowGuard = true;
        });
        try
        {
            engine.Execute(Script.Value);
            var data = engine.Intrinsics.Array.Construct(updates.Select(u => (JsValue)engine.Intrinsics.Uint8Array.Construct(u)).ToArray());
            var read = engine.Invoke(engine.GetValue("solo").Get("readSketch"), data,
                JsonSerializer.Serialize(new { pageSize, orientation, pattern }, Json), new Func<string, double, bool, double>(SketchFont.Measure));
            return JsonSerializer.Deserialize<SketchPage>(read.AsString(), Json)!;
        }
        catch (Exception e) when (e is TimeoutException or MemoryLimitExceededException or RecursionDepthOverflowException)
        {
            throw new SketchTooLargeException(e);
        }
        // The library has an exception of its own for this, which would be taken for a fault of the server's.
        catch (JintException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(e.Message, e, ct);
        }
        catch (Exception e) when (e is JintException or JsonException or InsufficientExecutionStackException)
        {
            throw new SketchDamagedException(e);
        }
    }

    public static byte[] Resource(string name)
    {
        using var stream = typeof(SketchReader).Assembly.GetManifestResourceStream("Solo.DesignDocs.Drawing.Generated." + name)
            ?? throw new InvalidOperationException($"{name} is missing from the package. Run npm run build in Solo.DesignDocs.Client/js before building it.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
