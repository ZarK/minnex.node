using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

public sealed class CopyDescriptorEncoderTests
{
    [Fact]
    public void CatalogHasCopyNceWithExpectedShapeAndCpuNode()
    {
        var model = ModelCatalog.Find(ModelCatalog.CopyNceId);
        Assert.Equal(ModelKind.CopyDescriptor, model.Kind);
        Assert.Equal(224, model.InputSize);
        Assert.Equal(512, model.EmbeddingDimension);
        Assert.Equal("Apache-2.0", model.Licence);
        var file = model.File(ModelFileRole.Model);
        Assert.Equal("copynce-vits-224.onnx", file.RelativePath);
        Assert.Equal(87_595_392, file.ByteSize);
        Assert.Equal("4e992b35d3c1c673c4d10d17b5cd347329a47afa17acbe4dd98de4d7c117ad06", file.Sha256);
        Assert.Equal(["/model/linear_head/bn/BatchNormalization"], file.CpuNodes);
    }

    [Fact]
    public void PrepareNormalizesSolidPictureWithImagenetStats()
    {
        var data = new byte[40 * 20 * 3];
        for (var i = 0; i < data.Length; i += 3)
        {
            data[i] = 100;
            data[i + 1] = 150;
            data[i + 2] = 200;
        }

        var tensor = CopyDescriptorEncoder.Prepare(new RgbPixels(40, 20, data));
        Assert.Equal(CopyDescriptorEncoder.TensorLength, tensor.Length);

        const int plane = CopyDescriptorEncoder.InputSize * CopyDescriptorEncoder.InputSize;
        var expectedR = ((100 / 255f) - 0.485f) / 0.229f;
        var expectedG = ((150 / 255f) - 0.456f) / 0.224f;
        var expectedB = ((200 / 255f) - 0.406f) / 0.225f;
        Assert.Equal(expectedR, tensor[0], 5);
        Assert.Equal(expectedG, tensor[plane], 5);
        Assert.Equal(expectedB, tensor[(2 * plane) + plane - 1], 5);
    }

    [Fact]
    public void PrepareStretchesNonSquarePictureToSquareWithoutCropping()
    {
        // Left half black, right half white, wider than tall: stretched 224x224 keeps left half dark and right half bright.
        var width = 448;
        var height = 112;
        var data = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = width / 2; x < width; x++)
            {
                var offset = ((y * width) + x) * 3;
                data[offset] = 255;
                data[offset + 1] = 255;
                data[offset + 2] = 255;
            }
        }

        var tensor = CopyDescriptorEncoder.Prepare(new RgbPixels(width, height, data));
        const int size = CopyDescriptorEncoder.InputSize;
        var leftRed = tensor[(size / 2 * size) + 20];
        var rightRed = tensor[(size / 2 * size) + (size - 20)];
        Assert.True(leftRed < -1.5f, $"Expected dark left side, got {leftRed}.");
        Assert.True(rightRed > 2.0f, $"Expected bright right side, got {rightRed}.");
    }

    [Fact]
    public void PrepareRejectsTruncatedPixelBuffer()
    {
        Assert.Throws<ArgumentException>(() => CopyDescriptorEncoder.Prepare(new RgbPixels(16, 16, new byte[10])));
        Assert.Throws<ArgumentOutOfRangeException>(() => CopyDescriptorEncoder.Prepare(new RgbPixels(0, 16, Array.Empty<byte>())));
    }
}
