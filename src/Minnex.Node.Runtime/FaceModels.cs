using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>A face model that cannot be used, with the reason.</summary>
public sealed class FaceModelException : Exception
{
    public FaceModelException(string reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }

    /// <summary><c>model_invalid</c>: ONNX Runtime cannot load the file, or the graph has other inputs or outputs.</summary>
    public string Reason { get; }

    /// <summary>A CPU session of a verified face model file, from the one session factory.</summary>
    internal static InferenceSession OpenCpuSession(string modelPath, int intraOpThreads)
    {
        try
        {
            return ModelSessions.Open(ModelDevice.Cpu, modelPath, intraOpThreads);
        }
        catch (OnnxRuntimeException exception)
        {
            throw new FaceModelException("model_invalid", $"ONNX Runtime could not load {Path.GetFileName(modelPath)}: {exception.Message}", exception);
        }
    }
}
