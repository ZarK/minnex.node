namespace Minnex.Node.Runtime;

/// <summary>
/// The identity and zero-shot calibration of one image model: its text and image embeddings share
/// the space <see cref="Dimension"/>, and a text matches an image with probability
/// sigmoid(<see cref="LogitScale"/> × cos + <see cref="LogitBias"/>). The id names the model and its
/// pinned revision, so that vectors of two models are never mixed.
/// </summary>
/// <param name="Revision">
/// The pinned files of the model's text side, for example their SHA-256 hashes, when known. Cached
/// text vectors are keyed by it with the id, so other bytes under the same id never reuse them.
/// </param>
public sealed record ImageTextModel(string Id, int Dimension, double LogitScale, double LogitBias, string? Revision = null)
{
    public ImageTextModel Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Dimension <= 0 || !double.IsFinite(LogitScale) || LogitScale <= 0 || !double.IsFinite(LogitBias))
        {
            throw new ArgumentException("An image model needs an id, a positive dimension, a positive finite logit scale and a finite logit bias.");
        }

        return this;
    }
}

/// <summary>
/// The text side of an image model. The readings embed their prompt lists through it once per model
/// and vocabulary version, and cache the result (<see cref="TextVectorCache"/>).
/// </summary>
public interface IImageTextEncoder
{
    ImageTextModel Model { get; }

    /// <summary>
    /// Embeds each text as it is given (the readings lower-case their prompts before they call this)
    /// and returns one L2-normalised vector of <see cref="ImageTextModel.Dimension"/> values per text,
    /// in the order of <paramref name="texts"/>.
    /// </summary>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}
