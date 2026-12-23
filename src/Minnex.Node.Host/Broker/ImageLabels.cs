namespace Minnex.Node.Host.Broker;

/// <summary>The labels of <c>image.tags</c> when a call names none: common things in photos, in plain words.</summary>
public static class ImageLabels
{
    /// <summary>A call without labels gets at most this many tags.</summary>
    public const int DefaultTop = 10;

    /// <summary>A call without labels gets tags with at least this score.</summary>
    public const double DefaultMinimumScore = 0.05;

    public static readonly IReadOnlyList<string> Default =
    [
        "a person", "a group of people", "a child", "a baby", "a selfie", "a portrait", "a wedding", "a party", "a birthday cake",
        "a dog", "a cat", "a horse", "a bird", "a fish", "a farm animal", "a wild animal",
        "a beach", "the sea", "a lake", "a river", "a waterfall", "a mountain", "a forest", "a field", "a garden", "flowers", "a tree",
        "snow", "a sunset", "the sky", "clouds", "a landscape",
        "a city street", "a building", "a house", "a church", "a bridge", "a monument", "a museum", "a shop", "a market", "a restaurant",
        "a room", "a kitchen", "a bedroom", "an office",
        "a car", "a bicycle", "a motorcycle", "a bus", "a train", "an airplane", "a boat",
        "a plate of food", "a meal", "a sandwich", "a pizza", "a cake", "fruit", "vegetables", "a cup of coffee", "a glass of wine", "a glass of beer", "a drink",
        "a sports activity", "a football match", "skiing", "cycling", "running", "swimming", "hiking", "a gym",
        "a document", "a receipt", "a book", "a sign", "a whiteboard", "a computer screen", "a screenshot", "a phone", "a map",
        "a concert", "a painting", "a drawing", "a toy", "clothes", "a Christmas tree",
    ];
}
