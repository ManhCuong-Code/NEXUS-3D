using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Formats.Schematic.Services;

namespace NEXUS3D.Parser.Tests;

public sealed class JsonModelFormatSnifferTests : IDisposable
{
    private readonly string _tempDir;

    public JsonModelFormatSnifferTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"nexus3d_sniffer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    [Theory]
    [InlineData("model.json", true)]
    [InlineData("my.model.v2.json", true)]
    [InlineData("model.geo.json", false)]
    [InlineData("model.voxel.json", false)]
    [InlineData("model.schem", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPlainJsonExtension_DistinguishesPlainJsonFromCompoundExtensions(string? path, bool expected)
    {
        Assert.Equal(expected, JsonModelFormatSniffer.IsPlainJsonExtension(path));
    }

    [Fact]
    public void DetectFromFile_Bedrock1160WithLargeMetadataPrefixPast4096Bytes_ReturnsBedrockGeometry()
    {
        string padding = new string('x', 5500);
        string json = $$"""
        {
          "format_version": "1.16.0",
          "__comment": "{{padding}}",
          "minecraft:geometry": [
            {
              "description": { "identifier": "geometry.large_prefix", "texture_width": 64, "texture_height": 64 },
              "bones": [ { "name": "root", "pivot": [0, 0, 0] } ]
            }
          ]
        }
        """;

        string path = Path.Combine(_tempDir, "large_bedrock_1160.json");
        File.WriteAllText(path, json, Encoding.UTF8);

        Assert.Equal(ModelFormatType.BedrockGeometry, JsonModelFormatSniffer.DetectFromFile(path));
    }

    [Fact]
    public void DetectFromFile_Bedrock180WithLargePrefixPast4096Bytes_ReturnsBedrockGeometry()
    {
        string padding = new string('y', 5500);
        string json = $$"""
        {
          "format_version": "1.8.0",
          "__metadata": "{{padding}}",
          "geometry.legacy_entity": {
            "texturewidth": 64,
            "textureheight": 32,
            "bones": [ { "name": "body", "pivot": [0, 0, 0] } ]
          }
        }
        """;

        string path = Path.Combine(_tempDir, "large_bedrock_180.json");
        File.WriteAllText(path, json, Encoding.UTF8);

        Assert.Equal(ModelFormatType.BedrockGeometry, JsonModelFormatSniffer.DetectFromFile(path));
    }

    [Fact]
    public void DetectFromFile_VoxelJsonContainingGeometryStringLiterals_ReturnsVoxelJsonWithoutFalsePositive()
    {
        string json = """
        {
          "format": "nexus:voxel_grid_v1",
          "metadata": {
            "note": "minecraft:geometry geometry.fake bones format_version"
          },
          "grid": {
            "size": [2, 2, 2],
            "palette": ["minecraft:stone"],
            "voxels": []
          }
        }
        """;

        string path = Path.Combine(_tempDir, "tricky_voxel.json");
        File.WriteAllText(path, json, Encoding.UTF8);

        Assert.Equal(ModelFormatType.VoxelJson, JsonModelFormatSniffer.DetectFromFile(path));
    }

    [Fact]
    public void DetectFromFile_AmbiguousAndAnimationOnlyJson_ReturnUnknown()
    {
        string ambiguousPath = Path.Combine(_tempDir, "ambiguous.json");
        File.WriteAllText(ambiguousPath, """{ "foo": 123, "bar": "baz" }""");
        Assert.Equal(ModelFormatType.Unknown, JsonModelFormatSniffer.DetectFromFile(ambiguousPath));

        string animPath = Path.Combine(_tempDir, "anim.json");
        File.WriteAllText(animPath, """{ "format_version": "1.8.0", "animations": { "animation.walk": {} } }""");
        Assert.Equal(ModelFormatType.Unknown, JsonModelFormatSniffer.DetectFromFile(animPath));
    }

    [Fact]
    public void DetectFromStream_SeekableAndUtf16Bom_PreservesPositionAndDoesNotDispose()
    {
        string padding = new string('z', 5000);
        string json = $$"""
        {
          "format_version": "1.16.0",
          "__pad": "{{padding}}",
          "minecraft:geometry": []
        }
        """;

        byte[] utf16WithBom = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(json)];
        using var ms = new MemoryStream(utf16WithBom);
        ms.Position = 0;

        var detected = JsonModelFormatSniffer.DetectFromStream(ms);

        Assert.Equal(ModelFormatType.BedrockGeometry, detected);
        Assert.Equal(0, ms.Position);
        Assert.True(ms.CanRead);
    }

    [Fact]
    public void DetectFromStream_NonSeekableStream_DetectsWithoutDisposing()
    {
        string json = """{ "format_version": "1.16.0", "minecraft:geometry": [] }""";
        using var inner = new MemoryStream(Encoding.UTF8.GetBytes(json));
        using var nonSeekable = new NonSeekableReadStream(inner);

        var detected = JsonModelFormatSniffer.DetectFromStream(nonSeekable);

        Assert.Equal(ModelFormatType.BedrockGeometry, detected);
        Assert.False(nonSeekable.WasDisposed);
    }

    [Fact]
    public void SchematicServiceRegistration_RegistersIModelFormatParserAndIModelFormatExporter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchematicFormatServices();

        using var provider = services.BuildServiceProvider();

        var modelParsers = provider.GetServices<IModelFormatParser>().ToList();
        var modelExporters = provider.GetServices<IModelFormatExporter>().ToList();

        Assert.Contains(modelParsers, p => p.SupportedFormat == ModelFormatType.Schematic);
        Assert.Contains(modelExporters, e => e.TargetFormat == ModelFormatType.Schematic);
    }

    private sealed class NonSeekableReadStream : Stream
    {
        private readonly Stream _inner;
        public bool WasDisposed { get; private set; }

        public NonSeekableReadStream(Stream inner) => _inner = inner;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}
