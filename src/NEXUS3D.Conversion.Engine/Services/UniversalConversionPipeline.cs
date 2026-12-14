using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using NEXUS3D.Conversion.Abstractions;
using NEXUS3D.Conversion.Abstractions.Interfaces;
using NEXUS3D.Conversion.Abstractions.Models;
using NEXUS3D.Domain.Coordinates;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Meshes;
using NEXUS3D.Domain.Rules;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Domain.Voxels;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Shared.Guards;
using ICoordinateConverter = NEXUS3D.Conversion.Abstractions.Interfaces.ICoordinateConverter;

namespace NEXUS3D.Conversion.Engine.Services;

/// <summary>
/// Universal multi-format 3D conversion orchestrator.
/// Strictly enforces conversion through the Universal Scene Model (USM) without direct pairwise converters.
/// </summary>
public sealed class UniversalConversionPipeline : IUniversalConversionPipeline
{
    private readonly IEnumerable<IFormatParser> _parsers;
    private readonly IEnumerable<IFormatExporter> _exporters;
    private readonly IConversionPlanner _planner;
    private readonly ICoordinateConverter _coordinateConverter;
    private readonly IVoxelToMeshConverter _voxelToMeshConverter;
    private readonly IMeshToVoxelConverter _meshToVoxelConverter;
    private readonly IBedrockCubeToMeshConverter _bedrockCubeConverter;
    private readonly IPolygonTriangulator _triangulator;
    private readonly IMaterialMappingService _materialMapper;
    private readonly IDataLossAnalyzer _lossAnalyzer;
    private readonly ILogger<UniversalConversionPipeline> _logger;
    private readonly IDynamicFormatProvider? _dynamicFormatProvider;
    private readonly IFormatRegistry? _formatRegistry;

    public UniversalConversionPipeline(
        IEnumerable<IFormatParser> parsers,
        IEnumerable<IFormatExporter> exporters,
        IConversionPlanner planner,
        ICoordinateConverter coordinateConverter,
        IVoxelToMeshConverter voxelToMeshConverter,
        IMeshToVoxelConverter meshToVoxelConverter,
        IBedrockCubeToMeshConverter bedrockCubeConverter,
        IPolygonTriangulator triangulator,
        IMaterialMappingService materialMapper,
        IDataLossAnalyzer lossAnalyzer,
        ILogger<UniversalConversionPipeline> logger,
        IDynamicFormatProvider? dynamicFormatProvider = null,
        IFormatRegistry? formatRegistry = null)
    {
        _parsers = Guard.NotNull(parsers);
        _exporters = Guard.NotNull(exporters);
        _planner = Guard.NotNull(planner);
        _coordinateConverter = Guard.NotNull(coordinateConverter);
        _voxelToMeshConverter = Guard.NotNull(voxelToMeshConverter);
        _meshToVoxelConverter = Guard.NotNull(meshToVoxelConverter);
        _bedrockCubeConverter = Guard.NotNull(bedrockCubeConverter);
        _triangulator = Guard.NotNull(triangulator);
        _materialMapper = Guard.NotNull(materialMapper);
        _lossAnalyzer = Guard.NotNull(lossAnalyzer);
        _logger = Guard.NotNull(logger);
        _dynamicFormatProvider = dynamicFormatProvider;
        _formatRegistry = formatRegistry;
    }

    public async Task<ConversionResult> ExecuteAsync(
        ConversionRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(request);

        ModelFormatType effectiveSourceFormat = request.SourceFormat;
        if (!string.IsNullOrWhiteSpace(request.SourceFilePath))
        {
            if (JsonModelFormatSniffer.IsPlainJsonExtension(request.SourceFilePath))
            {
                if (File.Exists(request.SourceFilePath) &&
                    effectiveSourceFormat is ModelFormatType.VoxelJson or ModelFormatType.BedrockGeometry or ModelFormatType.Unknown)
                {
                    var sniffed = JsonModelFormatSniffer.DetectFromFile(request.SourceFilePath);
                    if (sniffed is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
                    {
                        effectiveSourceFormat = sniffed;
                    }
                }
            }
            else if (effectiveSourceFormat == ModelFormatType.Unknown)
            {
                ModelFormatType detected = _formatRegistry is not null
                    ? (_formatRegistry.ResolveByFilePath(request.SourceFilePath)?.FormatType ?? ModelFormatType.Unknown)
                    : ConversionDomainRules.DetectFormatFromPath(request.SourceFilePath);
                if (detected != ModelFormatType.Unknown)
                {
                    effectiveSourceFormat = detected;
                }
            }
        }

        var effectiveRequest = effectiveSourceFormat != request.SourceFormat
            ? request with { SourceFormat = effectiveSourceFormat }
            : request;

        var context = new ConversionContext(effectiveRequest, cancellationToken);
        context.Stopwatch.Start();

        try
        {
            progress?.Report(0.05);
            context.Log($"Initiating conversion: '{Path.GetFileName(effectiveRequest.SourceFilePath)}' ({effectiveRequest.SourceFormat}) -> '{Path.GetFileName(effectiveRequest.TargetFilePath)}' ({effectiveRequest.TargetFormat}).");

            if (!File.Exists(effectiveRequest.SourceFilePath))
            {
                return Fail(context, "CONV_ERR_SRC_MISSING", $"Source file '{effectiveRequest.SourceFilePath}' does not exist.");
            }

            string fullSourcePath = Path.GetFullPath(effectiveRequest.SourceFilePath);

            // Step 1: Create Execution Plan
            progress?.Report(0.10);
            var planResult = await _planner.CreatePlanAsync(effectiveRequest, null, cancellationToken).ConfigureAwait(false);
            if (planResult.IsFailure || planResult.Value is null)
            {
                return Fail(context, planResult.ErrorCode ?? "CONV_PLAN_ERR", planResult.ErrorMessage ?? "Planning failed.");
            }

            context.Plan = planResult.Value;
            context.Log($"Plan generated: {context.Plan.StrategySummary}");

            // Loss policy guard
            if (effectiveRequest.Options?.LossPolicy == LossActionPolicy.AbortOnAnyLoss && context.Plan.LossReport.HasLoss)
            {
                return Fail(
                    context,
                    "CONV_ABORT_LOSS_POLICY",
                    $"Conversion aborted due to LossActionPolicy.AbortOnAnyLoss: detected {context.Plan.LossReport.Items.Count} loss item(s).");
            }

            // Step 2: Parse source format into USM (Scene3D)
            progress?.Report(0.20);
            Scene3D scene;
            if (effectiveRequest.ViewportPose is { } pose &&
                effectiveRequest.SourceFormat == ModelFormatType.BedrockGeometry &&
                effectiveRequest.TargetFormat == ModelFormatType.Schematic)
            {
                // Rasterization consumes meshes, so keep the editable scene intact.
                scene = pose.DeepClone();
            }
            else
            {
                IFormatParser parser = ResolveParser(effectiveRequest.SourceFormat, fullSourcePath);
                context.Log($"Decoding source stream with {parser.GetType().Name}...");

                await using var sourceStream = new FileStream(
                    fullSourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 65536,
                    useAsync: true);

                var parseOptions = new ParseOptions
                {
                    StrictValidation = false,
                    PreserveUnknownData = true,
                    SourceFileName = fullSourcePath,
                    BaseDirectory = Path.GetDirectoryName(fullSourcePath)
                };

                await using var transcodedUtf8Stream =
                    effectiveRequest.SourceFormat is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson ||
                    JsonModelFormatSniffer.IsPlainJsonExtension(fullSourcePath) ||
                    (parser is IModelFormatParser modelParser &&
                     modelParser.SupportedFormat is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
                        ? await TryTranscodeUtf16BomToUtf8Async(sourceStream, parseOptions.MaxInputBytes, cancellationToken).ConfigureAwait(false)
                        : null;
                Stream effectiveSourceStream = transcodedUtf8Stream ?? (Stream)sourceStream;

                var parseResult = await parser.ParseToSceneAsync(
                    effectiveSourceStream,
                    parseOptions,
                    cancellationToken).ConfigureAwait(false);

                if ((parseResult.IsFailure || parseResult.Value is null) &&
                    JsonModelFormatSniffer.IsPlainJsonExtension(fullSourcePath) &&
                    effectiveRequest.SourceFormat is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
                {
                    var alternateFormat = effectiveRequest.SourceFormat == ModelFormatType.BedrockGeometry
                        ? ModelFormatType.VoxelJson
                        : ModelFormatType.BedrockGeometry;
                    try
                    {
                        var altParser = ResolveParser(alternateFormat, fullSourcePath);
                        if (!ReferenceEquals(altParser, parser))
                        {
                            effectiveSourceStream.Position = 0;
                            var altResult = await altParser.ParseToSceneAsync(effectiveSourceStream, parseOptions, cancellationToken).ConfigureAwait(false);
                            if (altResult.IsSuccess && altResult.Value is not null)
                            {
                                parseResult = altResult;
                                effectiveRequest = effectiveRequest with { SourceFormat = alternateFormat };
                                context.Log($"Recovered plain .json parse using alternate format '{alternateFormat}'.");
                            }
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Alternate parser not registered; keep primary parse error
                    }
                }

                if (parseResult.IsFailure || parseResult.Value is null)
                {
                    return Fail(context, parseResult.Error.Code ?? "PARSE_FAILED", parseResult.Error.Message ?? "Parsing to USM failed.");
                }

                scene = parseResult.Value;
            }
            context.Scene = scene;
            context.Log($"Successfully parsed into USM: Scene '{scene.Name}' ({scene.CalculateStatistics().NodeCount} nodes).");

            // Step 3: Coordinate Adaptation
            bool blockPair = (effectiveRequest.SourceFormat, effectiveRequest.TargetFormat) is
                (ModelFormatType.Schematic, ModelFormatType.BedrockGeometry) or (ModelFormatType.BedrockGeometry, ModelFormatType.Schematic);
            if (context.Options.AdaptCoordinates && !blockPair)
            {
                progress?.Report(0.35);
                CoordinateSystem targetCoords = ResolveTargetCoordinates(effectiveRequest.TargetFormat);
                _coordinateConverter.AdaptCoordinates(
                    scene,
                    scene.Coordinates.CurrentSystem,
                    targetCoords,
                    new CoordinateTransformOptions(
                        Scale: context.Options.ScaleFactor,
                        InvertNormals: context.Options.InvertNormals,
                        InvertWindingOrder: context.Options.AutoCorrectWindingOrder));
                context.Log($"Adapted coordinates to {targetCoords.Handedness} {targetCoords.UpAxis} (Scale: {context.Options.ScaleFactor:F2}x).");
            }

            // Step 4: Geometry Adaptation
            progress?.Report(0.50);
            await ExecuteGeometryAdaptationAsync(scene, effectiveRequest, context, cancellationToken).ConfigureAwait(false);

            // Step 5: Triangulation (if enabled)
            if (context.Options.TriangulatePolygons)
            {
                progress?.Report(0.60);
                TriangulateSceneMeshes(scene);
                context.Log("Triangulated scene polygons into planar triangles.");
            }

            // Step 6: Material and Texture Mapping
            if (context.Options.PreserveMaterials)
            {
                progress?.Report(0.70);
                var matResult = await _materialMapper.MapMaterialsAsync(scene, effectiveRequest, cancellationToken).ConfigureAwait(false);
                if (matResult.IsFailure)
                {
                    context.Warn($"Material mapping returned warning: {matResult.ErrorMessage}");
                }
                else
                {
                    context.Log("Completed material and texture mapping.");
                }
            }

            // Step 7: Data Loss Audit
            progress?.Report(0.80);
            ConversionLossReport liveLossReport = _lossAnalyzer.AnalyzeLoss(scene, effectiveRequest.TargetFormat, context.Options);
            context.Log($"Data loss audit complete: Severity {liveLossReport.OverallSeverity} ({liveLossReport.Items.Count} items).");

            // Step 8: Export to Target Format
            progress?.Report(0.90);
            IFormatExporter exporter = ResolveExporter(effectiveRequest.TargetFormat, effectiveRequest.TargetFilePath);
            context.Log($"Serializing target format using {exporter.GetType().Name}...");

            string targetDir = Path.GetDirectoryName(Path.GetFullPath(effectiveRequest.TargetFilePath)) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(targetDir);

            bool writesBlockAtlas = effectiveRequest.SourceFormat == ModelFormatType.Schematic &&
                effectiveRequest.TargetFormat == ModelFormatType.BedrockGeometry &&
                !effectiveRequest.TargetFilePath.EndsWith(".mcpack", StringComparison.OrdinalIgnoreCase);
            var atlasPath = BedrockBlockRasterizer.TexturePath(effectiveRequest.TargetFilePath);
            byte[]? newAtlas = null;
            if (writesBlockAtlas)
            {
                var atlas = NEXUS3D.Formats.BedrockGeometry.Conversion.MinecraftBlockColors.Atlas();
                if (!File.Exists(atlasPath)) newAtlas = atlas;
                else if (new FileInfo(atlasPath).Length != atlas.Length ||
                    !(await File.ReadAllBytesAsync(atlasPath, cancellationToken)).SequenceEqual(atlas))
                    return Fail(context, "TEXTURE_EXISTS", $"Choose another output name to preserve the existing texture '{atlasPath}'.");
            }

            long targetBytesWritten;

            // Handle Bedrock Resource Pack packaging (.mcpack archive)
            if (effectiveRequest.TargetFormat == ModelFormatType.BedrockGeometry && effectiveRequest.TargetFilePath.EndsWith(".mcpack", StringComparison.OrdinalIgnoreCase))
            {
                context.Log("Packaging Bedrock Resource Pack archive (.mcpack) with manifest.json, models, and textures...");
                var packExporter = new NEXUS3D.Formats.BedrockGeometry.Exporting.BedrockResourcePackExporter();
                await packExporter.ExportResourcePackAsync(scene, effectiveRequest.TargetFilePath, createMcPackZip: true, cancellationToken).ConfigureAwait(false);
                targetBytesWritten = new FileInfo(effectiveRequest.TargetFilePath).Length;
                context.Log($"Generated Bedrock Resource Pack: {targetBytesWritten:N0} bytes.");
            }
            else
            {
                await using (var targetStream = new FileStream(
                    effectiveRequest.TargetFilePath,
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 65536,
                    useAsync: true))
                {
                    FormatExportReport exportReport = await exporter.ExportSceneAsync(
                        scene,
                        targetStream,
                        new ExportOptions { StrictMapping = false, PreserveUnknownData = true },
                        cancellationToken).ConfigureAwait(false);

                    if (!exportReport.IsSuccess)
                    {
                        return Fail(context, exportReport.Error?.Code ?? "EXPORT_FAILED", exportReport.Error?.Message ?? "Export failed.");
                    }

                    if (newAtlas != null)
                    {
                        await using var png = new FileStream(atlasPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        await png.WriteAsync(newAtlas, cancellationToken);
                    }
                    targetBytesWritten = exportReport.BytesWritten > 0 ? exportReport.BytesWritten : targetStream.Length;
                }
            }

            progress?.Report(1.0);
            context.Stopwatch.Stop();
            long sourceBytes = new FileInfo(fullSourcePath).Length;

            context.Log($"Conversion succeeded in {context.Stopwatch.ElapsedMilliseconds}ms. Output size: {targetBytesWritten} bytes.");

            return new ConversionResult(
                JobId: context.JobId,
                IsSuccess: true,
                ErrorMessage: null,
                ErrorCode: null,
                SourceFilePath: effectiveRequest.SourceFilePath,
                TargetFilePath: effectiveRequest.TargetFilePath,
                SourceFormat: effectiveRequest.SourceFormat,
                TargetFormat: effectiveRequest.TargetFormat,
                SourceSizeBytes: sourceBytes,
                TargetSizeBytes: targetBytesWritten,
                DurationMs: context.Stopwatch.ElapsedMilliseconds,
                LossReport: liveLossReport,
                Logs: context.Logs,
                Warnings: context.Warnings);
        }
        catch (OperationCanceledException)
        {
            context.Stopwatch.Stop();
            context.Log("Conversion was cancelled by caller.");
            return Fail(context, "CONV_CANCELLED", "Conversion was cancelled.", isCancelled: true);
        }
        catch (Exception ex)
        {
            context.Stopwatch.Stop();
            _logger.LogError(ex, "Unexpected error in conversion pipeline for '{SourcePath}'.", request.SourceFilePath);
            return Fail(context, "CONV_UNHANDLED_EXCEPTION", ex.Message);
        }
    }

    private async Task ExecuteGeometryAdaptationAsync(
        Scene3D scene,
        ConversionRequest request,
        ConversionContext context,
        CancellationToken cancellationToken)
    {
        Func<int, int, int, int, NEXUS3D.Domain.Voxels.BlockState> match =
            (r, g, b, _) => NEXUS3D.Formats.BedrockGeometry.Conversion.MinecraftBlockColors.Nearest(r, g, b);
        if (request.TargetFormat == ModelFormatType.Schematic &&
            request.SourceFormat is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson &&
            context.Options.MinecraftJar is { Length: > 0 } jar)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) throw new PlatformNotSupportedException();
            var palette = VersionPalette.Load(jar, cancellationToken);
            match = palette.Match;
            var ext = new NEXUS3D.Domain.Metadata.ExtensionData("minecraft:schematic");
            ext.Values["dataVersion"] = System.Text.Json.JsonSerializer.SerializeToElement(palette.DataVersion);
            scene.Metadata.Extensions["minecraft:schematic"] = ext;
            context.Log($"Minecraft DataVersion {palette.DataVersion}: {palette.Count} textured blocks");
        }
        if (request.SourceFormat == ModelFormatType.VoxelJson && request.TargetFormat == ModelFormatType.Schematic)
            VoxelJsonBlockColors.Apply(scene, request.SourceFilePath, cancellationToken, context.Warn, match);
        int edge = context.Options.SchematicLongestEdge;
        if (edge is < 0 or > 512) throw new ArgumentOutOfRangeException(nameof(context.Options.SchematicLongestEdge));
        if (edge > 0 && request.SourceFormat is (ModelFormatType.Schematic or ModelFormatType.VoxelJson) && request.TargetFormat == ModelFormatType.Schematic)
            SchematicResizer.Resize(scene, edge, cancellationToken);
        if (request.SourceFormat == ModelFormatType.BedrockGeometry && request.TargetFormat == ModelFormatType.Schematic)
            BedrockBlockRasterizer.Fill(scene, request.SourceFilePath, context.Options.TargetVoxelSize / context.Options.ScaleFactor, edge, cancellationToken, context.Warn, match);

        // 3. Mesh -> Voxel
        if (request.TargetFormat is ModelFormatType.Schematic or ModelFormatType.VoxelJson)
        {
            foreach (var node in scene.Graph.Traverse().ToList())
            {
                if (node.Object is not { } obj || obj.Meshes.Count == 0) continue;

                foreach (var mesh in obj.Meshes.ToList())
                {
                    var voxelResult = _meshToVoxelConverter.ConvertMeshToVoxelGrid(mesh, scene, new MeshToVoxelOptions(
                        Mode: context.Options.VoxelizationMode,
                        VoxelSize: context.Options.TargetVoxelSize,
                        MaxGridDimension: context.Options.TargetGridMaxResolution,
                        FillInterior: context.Options.SolidFillVoxels));

                    if (voxelResult.IsSuccess && voxelResult.Value is not null)
                    {
                        obj.VoxelGrids.Add(voxelResult.Value);
                        context.Log($"Voxelized mesh '{mesh.Name}' into VoxelGrid ({voxelResult.Value.GetVoxelCount()} voxels).");
                    }
                }

                obj.Meshes.Clear();
            }
        }

        await Task.CompletedTask;
    }

    private void TriangulateSceneMeshes(Scene3D scene)
    {
        foreach (var node in scene.Graph.Traverse())
        {
            if (node.Object is not { } obj) continue;
            for (int i = 0; i < obj.Meshes.Count; i++)
            {
                obj.Meshes[i] = _triangulator.TriangulateMesh(obj.Meshes[i]);
            }
        }
    }

    private static readonly char[] IdentifierSeparators = [':', '/', '-', '_', '.'];

    private static async Task<MemoryStream?> TryTranscodeUtf16BomToUtf8Async(
        Stream stream,
        long maxInputBytes,
        CancellationToken cancellationToken)
    {
        if (!stream.CanSeek)
        {
            return null;
        }

        long initialPosition = stream.Position;
        byte[] header = new byte[4];
        int headerRead = 0;
        while (headerRead < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(headerRead, header.Length - headerRead), cancellationToken).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            headerRead += n;
        }

        bool isUtf16Le = headerRead >= 2 &&
                         header[0] == 0xFF &&
                         header[1] == 0xFE &&
                         !(headerRead >= 4 && header[2] == 0x00 && header[3] == 0x00);
        bool isUtf16Be = headerRead >= 2 &&
                         header[0] == 0xFE &&
                         header[1] == 0xFF;

        if (!isUtf16Le && !isUtf16Be)
        {
            stream.Position = initialPosition;
            return null;
        }

        Encoding sourceEncoding = isUtf16Le ? Encoding.Unicode : Encoding.BigEndianUnicode;
        stream.Position = initialPosition + 2;

        long limit = maxInputBytes > 0 ? maxInputBytes : ParseOptions.Default.MaxInputBytes;
        using var utf16Buffer = new MemoryStream();
        byte[] buffer = new byte[65536];
        long totalRead = 0;
        while (true)
        {
            int toRead = (int)Math.Min(buffer.Length, limit - totalRead + 1);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > limit)
            {
                throw new InvalidDataException($"JSON stream exceeds maximum allowed size ({limit} bytes).");
            }

            await utf16Buffer.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        string decoded = sourceEncoding.GetString(utf16Buffer.GetBuffer(), 0, (int)utf16Buffer.Length);
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(decoded);
        return new MemoryStream(utf8Bytes, writable: false);
    }

    private IFormatParser ResolveParser(ModelFormatType formatType, string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        IFormatDescriptor? descriptor = _formatRegistry?.ResolveByFilePath(filePath);
        ModelFormatType effectiveFormat = formatType == ModelFormatType.Unknown &&
                                          descriptor is not null &&
                                          descriptor.FormatType is not ModelFormatType.Custom and not ModelFormatType.Unknown
            ? descriptor.FormatType
            : formatType;

        // 1. Check built-in parsers for known built-in formats
        if (effectiveFormat is not ModelFormatType.Custom and not ModelFormatType.Unknown)
        {
            foreach (var parser in _parsers)
            {
                if (effectiveFormat == ModelFormatType.Schematic &&
                    (parser.FormatIdentifier.Contains("sponge", StringComparison.OrdinalIgnoreCase) ||
                     parser.FormatIdentifier.Contains("schematic", StringComparison.OrdinalIgnoreCase)))
                {
                    return parser;
                }

                if (effectiveFormat == ModelFormatType.VoxelJson &&
                    parser.FormatIdentifier.Contains("voxel", StringComparison.OrdinalIgnoreCase))
                {
                    return parser;
                }

                if (effectiveFormat == ModelFormatType.BedrockGeometry &&
                    parser.FormatIdentifier.Contains("bedrock", StringComparison.OrdinalIgnoreCase))
                {
                    return parser;
                }
            }
        }

        bool excludeBuiltInNonCustom = effectiveFormat is ModelFormatType.Custom or ModelFormatType.Unknown ||
                                       descriptor?.FormatType is ModelFormatType.Custom or ModelFormatType.Unknown;

        var allParsers = GetAllParsers().ToList();
        IReadOnlyList<IFormatParser> candidates = excludeBuiltInNonCustom
            ? allParsers.Where(p => p is not IModelFormatParser mp || mp.SupportedFormat is ModelFormatType.Custom or ModelFormatType.Unknown).ToList()
            : allParsers;

        if (descriptor is not null)
        {
            var matched = MatchByDescriptor(
                candidates,
                p => p.FormatIdentifier,
                descriptor,
                allowFormatNameFallback: !excludeBuiltInNonCustom);
            if (matched is not null) return matched;
        }

        // Fallback when descriptor is unavailable or unmatched: priority match on extension among filtered candidates
        string cleanExt = ext.TrimStart('.');
        if (!string.IsNullOrEmpty(cleanExt))
        {
            var exactExt = candidates.FirstOrDefault(p => p.FormatIdentifier.Equals(cleanExt, StringComparison.OrdinalIgnoreCase));
            if (exactExt is not null) return exactExt;

            var tokenExt = candidates.FirstOrDefault(p => TokenizeIdentifier(p.FormatIdentifier).Contains(cleanExt, StringComparer.OrdinalIgnoreCase));
            if (tokenExt is not null) return tokenExt;

            var containsExt = candidates.FirstOrDefault(p => p.FormatIdentifier.Contains(cleanExt, StringComparison.OrdinalIgnoreCase));
            if (containsExt is not null) return containsExt;
        }

        if (!excludeBuiltInNonCustom)
        {
            string fmtName = effectiveFormat.ToString();
            var fmtMatch = candidates.FirstOrDefault(p => p.FormatIdentifier.Contains(fmtName, StringComparison.OrdinalIgnoreCase));
            if (fmtMatch is not null) return fmtMatch;
        }

        throw new InvalidOperationException($"No registered IFormatParser found for format '{formatType}' or extension '{ext}'.");
    }

    private IFormatExporter ResolveExporter(ModelFormatType formatType, string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        IFormatDescriptor? descriptor = _formatRegistry?.ResolveByFilePath(filePath);
        ModelFormatType effectiveFormat = formatType == ModelFormatType.Unknown &&
                                          descriptor is not null &&
                                          descriptor.FormatType is not ModelFormatType.Custom and not ModelFormatType.Unknown
            ? descriptor.FormatType
            : formatType;

        // 1. Check built-in exporters for known built-in formats
        if (effectiveFormat is not ModelFormatType.Custom and not ModelFormatType.Unknown)
        {
            foreach (var exporter in _exporters)
            {
                if (effectiveFormat == ModelFormatType.Schematic &&
                    (exporter.FormatIdentifier.Contains("sponge", StringComparison.OrdinalIgnoreCase) ||
                     exporter.FormatIdentifier.Contains("schematic", StringComparison.OrdinalIgnoreCase)))
                {
                    // Prefer Sponge v3 for .schem, or Legacy for .schematic
                    if (ext == ".schematic" && exporter.FormatIdentifier.Contains("legacy", StringComparison.OrdinalIgnoreCase))
                    {
                        return exporter;
                    }

                    if (ext == ".schem" && exporter.FormatIdentifier.Contains("sponge", StringComparison.OrdinalIgnoreCase))
                    {
                        return exporter;
                    }

                    return exporter;
                }

                if (effectiveFormat == ModelFormatType.VoxelJson &&
                    exporter.FormatIdentifier.Contains("voxel", StringComparison.OrdinalIgnoreCase))
                {
                    return exporter;
                }

                if (effectiveFormat == ModelFormatType.BedrockGeometry &&
                    exporter.FormatIdentifier.Contains("bedrock", StringComparison.OrdinalIgnoreCase))
                {
                    return exporter;
                }
            }
        }

        bool excludeBuiltInNonCustom = effectiveFormat is ModelFormatType.Custom or ModelFormatType.Unknown ||
                                       descriptor?.FormatType is ModelFormatType.Custom or ModelFormatType.Unknown;

        var allExporters = GetAllExporters().ToList();
        IReadOnlyList<IFormatExporter> candidates = excludeBuiltInNonCustom
            ? allExporters.Where(e => e is not IModelFormatExporter me || me.TargetFormat is ModelFormatType.Custom or ModelFormatType.Unknown).ToList()
            : allExporters;

        if (descriptor is not null)
        {
            var matched = MatchByDescriptor(
                candidates,
                e => e.FormatIdentifier,
                descriptor,
                allowFormatNameFallback: !excludeBuiltInNonCustom);
            if (matched is not null) return matched;
        }

        // Fallback when descriptor is unavailable or unmatched: priority match on extension among filtered candidates
        string cleanExt = ext.TrimStart('.');
        if (!string.IsNullOrEmpty(cleanExt))
        {
            var exactExt = candidates.FirstOrDefault(e => e.FormatIdentifier.Equals(cleanExt, StringComparison.OrdinalIgnoreCase));
            if (exactExt is not null) return exactExt;

            var tokenExt = candidates.FirstOrDefault(e => TokenizeIdentifier(e.FormatIdentifier).Contains(cleanExt, StringComparer.OrdinalIgnoreCase));
            if (tokenExt is not null) return tokenExt;

            var containsExt = candidates.FirstOrDefault(e => e.FormatIdentifier.Contains(cleanExt, StringComparison.OrdinalIgnoreCase));
            if (containsExt is not null) return containsExt;
        }

        if (!excludeBuiltInNonCustom)
        {
            string fmtName = effectiveFormat.ToString();
            var fmtMatch = candidates.FirstOrDefault(e => e.FormatIdentifier.Contains(fmtName, StringComparison.OrdinalIgnoreCase));
            if (fmtMatch is not null) return fmtMatch;
        }

        throw new InvalidOperationException($"No registered IFormatExporter found for format '{formatType}' or extension '{ext}'.");
    }

    private static T? MatchByDescriptor<T>(
        IReadOnlyList<T> candidates,
        Func<T, string> getIdentifier,
        IFormatDescriptor descriptor,
        bool allowFormatNameFallback)
        where T : class
    {
        string? shortCode = string.IsNullOrWhiteSpace(descriptor.ShortCode) ? null : descriptor.ShortCode.Trim();
        string primaryExtNoDot = descriptor.PrimaryExtension.TrimStart('.');
        var cleanExtensions = descriptor.SupportedExtensions
            .Select(e => e.Trim().TrimStart('.'))
            .Where(e => !string.IsNullOrEmpty(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 1. Exact ShortCode match
        if (shortCode is not null)
        {
            var exactShortCode = candidates.FirstOrDefault(c =>
                getIdentifier(c).Equals(shortCode, StringComparison.OrdinalIgnoreCase));
            if (exactShortCode is not null) return exactShortCode;
        }

        // 2. Exact delimited token match on FormatIdentifier matching ShortCode or PrimaryExtension
        var tokenMatch = candidates.FirstOrDefault(c =>
        {
            var tokens = TokenizeIdentifier(getIdentifier(c));
            return (shortCode is not null && tokens.Contains(shortCode, StringComparer.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(primaryExtNoDot) && tokens.Contains(primaryExtNoDot, StringComparer.OrdinalIgnoreCase));
        });
        if (tokenMatch is not null) return tokenMatch;

        // 3. Exact PrimaryExtension or SupportedExtensions clean token match
        var extTokenMatch = candidates.FirstOrDefault(c =>
        {
            string id = getIdentifier(c);
            if (!string.IsNullOrEmpty(primaryExtNoDot) &&
                id.Equals(primaryExtNoDot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (cleanExtensions.Count == 0) return false;
            var tokens = TokenizeIdentifier(id);
            return cleanExtensions.Any(clean =>
                id.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                tokens.Contains(clean, StringComparer.OrdinalIgnoreCase));
        });
        if (extTokenMatch is not null) return extTokenMatch;

        // 4. Final substring fallback among filtered candidates
        string? formatName = allowFormatNameFallback ? descriptor.FormatType.ToString() : null;
        return candidates.FirstOrDefault(c =>
        {
            string id = getIdentifier(c);
            return (shortCode is not null && id.Contains(shortCode, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(formatName) && id.Contains(formatName, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(primaryExtNoDot) && id.Contains(primaryExtNoDot, StringComparison.OrdinalIgnoreCase)) ||
                   cleanExtensions.Any(clean => id.Contains(clean, StringComparison.OrdinalIgnoreCase));
        });
    }

    private static string[] TokenizeIdentifier(string? identifier) =>
        string.IsNullOrWhiteSpace(identifier)
            ? []
            : identifier.Split(IdentifierSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private IEnumerable<IFormatParser> GetAllParsers() =>
        _dynamicFormatProvider is not null ? _parsers.Concat(_dynamicFormatProvider.GetParsers()) : _parsers;

    private IEnumerable<IFormatExporter> GetAllExporters() =>
        _dynamicFormatProvider is not null ? _exporters.Concat(_dynamicFormatProvider.GetExporters()) : _exporters;

    private static CoordinateSystem ResolveTargetCoordinates(ModelFormatType format) => format switch
    {
        ModelFormatType.BedrockGeometry => CoordinateSystem.BedrockDefault,
        _ => CoordinateSystem.DefaultUsm
    };

    private static ConversionResult Fail(
        ConversionContext context,
        string code,
        string message,
        bool isCancelled = false)
    {
        context.Log($"[ERROR] {code}: {message}");
        return ConversionResult.Failure(
            jobId: context.JobId,
            sourcePath: context.Request.SourceFilePath,
            targetPath: context.Request.TargetFilePath,
            sourceFormat: context.Request.SourceFormat,
            targetFormat: context.Request.TargetFormat,
            errorCode: code,
            errorMessage: message,
            durationMs: context.Stopwatch.ElapsedMilliseconds,
            lossReport: context.Plan?.LossReport,
            logs: context.Logs,
            warnings: context.Warnings);
    }
}
