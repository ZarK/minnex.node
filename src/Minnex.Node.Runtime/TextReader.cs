namespace Minnex.Node.Runtime;

/// <summary>What a text reader read in one picture: the lines in reading order, and the angle of the text in degrees, clockwise.</summary>
public sealed record TextRecognition(IReadOnlyList<string> Lines, double? Angle);

/// <summary>
/// An engine that reads the text in a picture. Each reading is stored with the engine's identity, version and
/// language, so a reading by one engine is never taken for a reading by another. A reader reads pictures on several
/// threads at once.
/// </summary>
public interface ITextReader : IDisposable
{
    /// <summary>The identity of the engine, recorded with each reading.</summary>
    string Engine { get; }

    /// <summary>The version of the engine, recorded with each reading.</summary>
    string EngineVersion { get; }

    /// <summary>The BCP-47 tag of the language or languages the engine reads.</summary>
    string LanguageTag { get; }

    /// <summary>The largest width or height the engine reads; a larger picture is recorded as too large.</summary>
    int MaxImageDimension { get; }

    /// <summary>Reads an opaque 8-bit picture: the lines in reading order and the text angle.</summary>
    TextRecognition Recognize(BgrPixels picture, CancellationToken cancellationToken);
}
