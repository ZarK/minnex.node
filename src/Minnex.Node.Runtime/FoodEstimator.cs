namespace Minnex.Node.Runtime;

/// <summary>What CalorieK reads of one food photo: energy in kcal, the rest in grams.</summary>
public sealed record FoodEstimate(double Kcal, double Mass, double Protein, double Carbs, double Fat);

/// <summary>
/// CalorieK: a SigLIP 2 base vision tower with a nutrition head, exported to ONNX. It takes the 224 x 224 input of the
/// SigLIP 2 image processor and returns five numbers. The export holds one batch size, so each photo runs alone, and it
/// runs on the CPU (about 55 ms): a food reading happens beside a large model that needs the graphics memory.
/// </summary>
public sealed class FoodEstimator
{
    public const string InputName = "pixel_values";
    public const string OutputName = "nutrition";

    private const int InputSize = 224;
    private const int Outputs = 5;

    private readonly ModelRuntime runtime;
    private readonly string modelPath;

    public FoodEstimator(ModelRuntime runtime, VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
    }

    /// <summary>The estimates of prepared inputs (<see cref="SiglipImageEncoder.Prepare"/>), in their order.</summary>
    public async Task<FoodEstimate[]> EstimateAsync(IReadOnlyList<float[]> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var rows = await ModelBatchRunner.RunAsync(runtime, modelPath, InputName, OutputName, inputs, 3 * InputSize * InputSize, new long[] { 3, InputSize, InputSize }, batchSize: 1, Outputs, priority, cancellationToken, normalize: false, onCpu: true).ConfigureAwait(false);
        return rows.Select(row => new FoodEstimate(row[0], row[1], row[2], row[3], row[4])).ToArray();
    }
}
