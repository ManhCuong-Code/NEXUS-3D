using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using NEXUS3D.Application.Interfaces;
using NEXUS3D.Domain.Enums;
using NEXUS3D.Domain.Scene;
using NEXUS3D.Formats.Abstractions;
using NEXUS3D.Shared.Guards;
using NEXUS3D.Shared.Results;

namespace NEXUS3D.Application.UseCases;

/// <summary>
/// Universal model loading service providing format identification, content sniffing, and parser orchestration.
/// </summary>
public sealed class ModelLoadingService : IModelLoadingService
{
    private readonly IFormatRegistry _formatRegistry;
    private readonly IEnumerable<IFormatParser> _parsers;
    private readonly ILogger<ModelLoadingService> _logger;
    private readonly IDynamicFormatProvider? _dynamicFormatProvider;

    public ModelLoadingService(
        IFormatRegistry formatRegistry,
        IEnumerable<IFormatParser> parsers,
        ILogger<ModelLoadingService> logger,
        IDynamicFormatProvider? dynamicFormatProvider = null)
    {
        _formatRegistry = Guard.NotNull(formatRegistry);
        _parsers = Guard.NotNull(parsers);
        _logger = Guard.NotNull(logger);
        _dynamicFormatProvider = dynamicFormatProvider;
    }

    public IFormatDescriptor? DetectFormat(string filePath) =>
        DetectFormatInternal(filePath, stream: null);

    private IFormatDescriptor? DetectFormatInternal(string filePath, Stream? stream)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        string fileName = Path.GetFileName(filePath).ToLowerInvariant();

        // 1. Check compound extensions first
        if (fileName.EndsWith(".geo.json", StringComparison.OrdinalIgnoreCase))
        {
            return _formatRegistry.GetByFormatType(ModelFormatType.BedrockGeometry)
                ?? _formatRegistry.GetAllFormats().FirstOrDefault(d => d.ShortCode.Equals("GEO", StringComparison.OrdinalIgnoreCase));
        }

        if (fileName.EndsWith(".voxel.json", StringComparison.OrdinalIgnoreCase))
        {
            return _formatRegistry.GetByFormatType(ModelFormatType.VoxelJson)
                ?? _formatRegistry.GetAllFormats().FirstOrDefault(d => d.ShortCode.Equals("JSON", StringComparison.OrdinalIgnoreCase));
        }

        // 2. Generic .json - sniff content structurally to distinguish Bedrock Geometry from Voxel JSON
        if (JsonModelFormatSniffer.IsPlainJsonExtension(fileName))
        {
            ModelFormatType sniffed = ModelFormatType.Unknown;
            if (stream is not null)
            {
                sniffed = JsonModelFormatSniffer.DetectFromStream(stream);
            }
            else if (File.Exists(filePath))
            {
                sniffed = JsonModelFormatSniffer.DetectFromFile(filePath);
            }

            if (sniffed is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
            {
                var matched = _formatRegistry.GetByFormatType(sniffed);
                if (matched is not null)
                {
                    return matched;
                }
            }

            // Fallback for non-existent or ambiguous .json: explicit bedrock hint or VoxelJson default
            return fileName.Contains("bedrock", StringComparison.OrdinalIgnoreCase)
                ? (_formatRegistry.GetByFormatType(ModelFormatType.BedrockGeometry) ?? _formatRegistry.GetByFormatType(ModelFormatType.VoxelJson))
                : (_formatRegistry.GetByFormatType(ModelFormatType.VoxelJson) ?? _formatRegistry.GetByFormatType(ModelFormatType.BedrockGeometry));
        }

        // 3. Known single extensions
        if (fileName.EndsWith(".schem", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".schematic", StringComparison.OrdinalIgnoreCase))
        {
            return _formatRegistry.GetByFormatType(ModelFormatType.Schematic);
        }


        // 4. Fallback to format registry file resolution (supports plugins and custom formats)
        var registryMatch = _formatRegistry.ResolveByFilePath(filePath);
        if (registryMatch is not null)
        {
            return registryMatch;
        }

        // 5. Broad scan across all registered formats
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return _formatRegistry.GetAllFormats().FirstOrDefault(d =>
            d.SupportedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<OperationResult<Scene3D>> LoadModelAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return OperationResult<Scene3D>.Failure("FILE_NOT_FOUND", $"The specified 3D model file does not exist: '{filePath}'.");
        }

        if (TryGetUnsupportedImportFailure(filePath) is { } unsupportedFailure)
        {
            return unsupportedFailure;
        }

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            var descriptor = DetectFormat(fullPath);
            if (descriptor is null)
            {
                return OperationResult<Scene3D>.Failure("UNSUPPORTED_FORMAT", $"Unsupported or unrecognized 3D format: '{Path.GetExtension(fullPath)}'.");
            }

            var parser = ResolveParser(descriptor);
            if (parser is null)
            {
                return OperationResult<Scene3D>.Failure("PARSER_NOT_FOUND", $"No parser available for format '{descriptor.DisplayName}' ({descriptor.ShortCode}).");
            }

            _logger.LogInformation("Loading 3D model '{Path}' using parser '{ParserId}' ({Format})",
                Path.GetFileName(fullPath), parser.FormatIdentifier, descriptor.DisplayName);

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, useAsync: true);
            var parseOptions = new ParseOptions
            {
                StrictValidation = false,
                PreserveUnknownData = true,
                SourceFileName = fullPath,
                BaseDirectory = Path.GetDirectoryName(fullPath)
            };

            await using var transcodedUtf8Stream = descriptor.FormatType is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson
                ? await TryTranscodeUtf16BomToUtf8Async(stream, parseOptions.MaxInputBytes, cancellationToken)
                : null;
            Stream effectiveStream = transcodedUtf8Stream ?? (Stream)stream;

            var parseResult = await parser.ParseToSceneAsync(effectiveStream, parseOptions, cancellationToken);
            if ((parseResult.IsFailure || parseResult.Value is null) &&
                JsonModelFormatSniffer.IsPlainJsonExtension(fullPath) &&
                descriptor.FormatType is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
            {
                // If initial plain-.json parser failed, attempt alternate JSON parser (Bedrock <-> VoxelJson)
                var alternateType = descriptor.FormatType == ModelFormatType.BedrockGeometry
                    ? ModelFormatType.VoxelJson
                    : ModelFormatType.BedrockGeometry;
                var alternateDesc = _formatRegistry.GetByFormatType(alternateType);
                if (alternateDesc is not null)
                {
                    var altParser = ResolveParser(alternateDesc);
                    if (altParser is not null && !ReferenceEquals(altParser, parser))
                    {
                        effectiveStream.Position = 0;
                        var altResult = await altParser.ParseToSceneAsync(effectiveStream, parseOptions, cancellationToken);
                        if (altResult.IsSuccess && altResult.Value is not null)
                        {
                            parseResult = altResult;
                            descriptor = alternateDesc;
                            parser = altParser;
                        }
                    }
                }
            }

            if (parseResult.IsFailure || parseResult.Value is null)
            {
                string errMsg = !string.IsNullOrWhiteSpace(parseResult.Error.Message) ? parseResult.Error.Message : "Parsing produced no scene data.";
                _logger.LogWarning("Failed to parse 3D model '{Path}': {Error}", fullPath, errMsg);
                return OperationResult<Scene3D>.Failure("PARSE_FAILED", errMsg);
            }

            var scene = parseResult.Value;
            if (string.IsNullOrWhiteSpace(scene.Name))
            {
                scene.Name = Path.GetFileNameWithoutExtension(fullPath);
            }

            _logger.LogInformation("Successfully loaded 3D model '{Name}' ({Nodes} nodes, {Materials} materials).",
                scene.Name, scene.Graph.Root.Children.Count, scene.Materials.Count);

            return OperationResult<Scene3D>.Success(scene);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<Scene3D>.Failure("CANCELLED", "Model loading operation was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error loading model file '{Path}'", filePath);
            return OperationResult<Scene3D>.Failure("LOAD_ERROR", $"Failed to open model: {ex.Message}");
        }
    }

    public async Task<OperationResult<Scene3D>> LoadModelFromStreamAsync(
        Stream stream,
        string fileNameOrExtension,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (TryGetUnsupportedImportFailure(fileNameOrExtension) is { } unsupportedFailure)
        {
            return unsupportedFailure;
        }

        MemoryStream? bufferedStream = null;
        MemoryStream? transcodedUtf8Stream = null;
        try
        {
            bool isPlainJson = JsonModelFormatSniffer.IsPlainJsonExtension(fileNameOrExtension);
            Stream effectiveStream = stream;

            // Buffer non-seekable plain-.json streams locally so sniffing, primary parse, and fallback can rewind cleanly
            if (isPlainJson && !stream.CanSeek)
            {
                bufferedStream = new MemoryStream();
                await CopyBoundedAsync(stream, bufferedStream, ParseOptions.Default.MaxInputBytes, cancellationToken);
                bufferedStream.Position = 0;
                effectiveStream = bufferedStream;
            }

            long initialPosition = effectiveStream.CanSeek ? effectiveStream.Position : 0;

            var descriptor = DetectFormatInternal(fileNameOrExtension, isPlainJson ? effectiveStream : null);
            if (descriptor is null)
            {
                return OperationResult<Scene3D>.Failure("UNSUPPORTED_FORMAT", $"Unsupported or unrecognized format identifier: '{fileNameOrExtension}'.");
            }

            var parser = ResolveParser(descriptor);
            if (parser is null)
            {
                return OperationResult<Scene3D>.Failure("PARSER_NOT_FOUND", $"No parser available for format '{descriptor.DisplayName}'.");
            }

            if (effectiveStream.CanSeek)
            {
                effectiveStream.Position = initialPosition;
            }

            string? baseDir = null;
            if (!string.IsNullOrWhiteSpace(fileNameOrExtension) && Path.IsPathRooted(fileNameOrExtension))
            {
                baseDir = Path.GetDirectoryName(fileNameOrExtension);
            }

            var parseOptions = new ParseOptions
            {
                StrictValidation = false,
                PreserveUnknownData = true,
                SourceFileName = fileNameOrExtension,
                BaseDirectory = baseDir
            };

            if (descriptor.FormatType is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
            {
                if (!effectiveStream.CanSeek)
                {
                    bufferedStream = new MemoryStream();
                    await CopyBoundedAsync(effectiveStream, bufferedStream, parseOptions.MaxInputBytes, cancellationToken);
                    bufferedStream.Position = 0;
                    effectiveStream = bufferedStream;
                    initialPosition = 0;
                }

                transcodedUtf8Stream = await TryTranscodeUtf16BomToUtf8Async(effectiveStream, parseOptions.MaxInputBytes, cancellationToken);
                if (transcodedUtf8Stream is not null)
                {
                    effectiveStream = transcodedUtf8Stream;
                    initialPosition = 0;
                }
            }

            var parseResult = await parser.ParseToSceneAsync(effectiveStream, parseOptions, cancellationToken);
            if ((parseResult.IsFailure || parseResult.Value is null) &&
                isPlainJson &&
                effectiveStream.CanSeek &&
                descriptor.FormatType is ModelFormatType.BedrockGeometry or ModelFormatType.VoxelJson)
            {
                var alternateType = descriptor.FormatType == ModelFormatType.BedrockGeometry
                    ? ModelFormatType.VoxelJson
                    : ModelFormatType.BedrockGeometry;
                var alternateDesc = _formatRegistry.GetByFormatType(alternateType);
                if (alternateDesc is not null)
                {
                    var altParser = ResolveParser(alternateDesc);
                    if (altParser is not null && !ReferenceEquals(altParser, parser))
                    {
                        effectiveStream.Position = initialPosition;
                        var altResult = await altParser.ParseToSceneAsync(effectiveStream, parseOptions, cancellationToken);
                        if (altResult.IsSuccess && altResult.Value is not null)
                        {
                            parseResult = altResult;
                        }
                    }
                }
            }

            if (parseResult.IsFailure || parseResult.Value is null)
            {
                string errMsg = !string.IsNullOrWhiteSpace(parseResult.Error.Message) ? parseResult.Error.Message : "Stream parsing failed.";
                return OperationResult<Scene3D>.Failure("PARSE_FAILED", errMsg);
            }

            return OperationResult<Scene3D>.Success(parseResult.Value);
        }
        catch (Exception ex)
        {
            return OperationResult<Scene3D>.Failure("STREAM_ERROR", ex.Message);
        }
        finally
        {
            if (transcodedUtf8Stream is not null)
            {
                await transcodedUtf8Stream.DisposeAsync();
            }

            if (bufferedStream is not null)
            {
                await bufferedStream.DisposeAsync();
            }
        }
    }

    private IEnumerable<IFormatParser> GetAllParsers() =>
        _dynamicFormatProvider is not null
            ? _parsers.Concat(_dynamicFormatProvider.GetParsers())
            : _parsers;

    private static OperationResult<Scene3D>? TryGetUnsupportedImportFailure(string? filePathOrName)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName))
        {
            return null;
        }

        string trimmed = filePathOrName.Trim();
        if (trimmed.EndsWith(".litematic", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult<Scene3D>.Failure(
                "UNSUPPORTED_IMPORT",
                "Litematica (.litematic) import is not supported yet. Please export or convert the schematic to Sponge (.schem) or legacy (.schematic) format.");
        }

        if (trimmed.EndsWith(".mcpack", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult<Scene3D>.Failure(
                "UNSUPPORTED_IMPORT",
                "Minecraft Bedrock Resource Pack (.mcpack) archive import is not supported yet. Please extract and open the .geo.json file inside models/entity/.");
        }

        return null;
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
            int n = await stream.ReadAsync(header.AsMemory(headerRead, header.Length - headerRead), cancellationToken);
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

        using var utf16Buffer = new MemoryStream();
        await CopyBoundedAsync(stream, utf16Buffer, maxInputBytes, cancellationToken);

        string decoded = sourceEncoding.GetString(utf16Buffer.GetBuffer(), 0, (int)utf16Buffer.Length);
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(decoded);
        return new MemoryStream(utf8Bytes, writable: false);
    }

    private static async Task CopyBoundedAsync(
        Stream source,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        long limit = maxBytes > 0 ? maxBytes : ParseOptions.Default.MaxInputBytes;
        byte[] buffer = new byte[65536];
        long totalRead = 0;
        while (true)
        {
            int toRead = (int)Math.Min(buffer.Length, limit - totalRead + 1);
            int read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > limit)
            {
                throw new InvalidDataException($"JSON stream exceeds maximum allowed size ({limit} bytes).");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private IFormatParser? ResolveParser(IFormatDescriptor descriptor)
    {
        var allParsers = GetAllParsers().ToList();

        // 1. Direct type match via IModelFormatParser (skip Custom/Unknown to prevent cross-plugin collisions)
        bool isCustomOrUnknown = descriptor.FormatType is ModelFormatType.Custom or ModelFormatType.Unknown;
        if (!isCustomOrUnknown)
        {
            var modelParser = allParsers.OfType<IModelFormatParser>().FirstOrDefault(p => p.SupportedFormat == descriptor.FormatType);
            if (modelParser is IFormatParser fp) return fp;
        }

        // For Custom/Unknown formats, exclude built-in non-Custom parsers (e.g. "voxel:json")
        IReadOnlyList<IFormatParser> candidates = isCustomOrUnknown
            ? allParsers.Where(p => p is not IModelFormatParser mp || mp.SupportedFormat is ModelFormatType.Custom or ModelFormatType.Unknown).ToList()
            : allParsers;

        string? shortCode = string.IsNullOrWhiteSpace(descriptor.ShortCode) ? null : descriptor.ShortCode.Trim();
        string primaryExtNoDot = descriptor.PrimaryExtension.TrimStart('.');
        var cleanExtensions = descriptor.SupportedExtensions
            .Select(e => e.Trim().TrimStart('.'))
            .Where(e => !string.IsNullOrEmpty(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 2. Exact ShortCode match
        if (shortCode is not null)
        {
            var exactShortCode = candidates.FirstOrDefault(p =>
                p.FormatIdentifier.Equals(shortCode, StringComparison.OrdinalIgnoreCase));
            if (exactShortCode is not null) return exactShortCode;
        }

        // 3. Exact delimited token match on FormatIdentifier matching ShortCode or PrimaryExtension
        var tokenMatch = candidates.FirstOrDefault(p =>
        {
            var tokens = TokenizeIdentifier(p.FormatIdentifier);
            return (shortCode is not null && tokens.Contains(shortCode, StringComparer.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(primaryExtNoDot) && tokens.Contains(primaryExtNoDot, StringComparer.OrdinalIgnoreCase));
        });
        if (tokenMatch is not null) return tokenMatch;

        // 4. Exact PrimaryExtension or SupportedExtensions clean token match
        var extTokenMatch = candidates.FirstOrDefault(p =>
        {
            if (!string.IsNullOrEmpty(primaryExtNoDot) &&
                p.FormatIdentifier.Equals(primaryExtNoDot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (cleanExtensions.Count == 0) return false;
            var tokens = TokenizeIdentifier(p.FormatIdentifier);
            return cleanExtensions.Any(clean =>
                p.FormatIdentifier.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                tokens.Contains(clean, StringComparer.OrdinalIgnoreCase));
        });
        if (extTokenMatch is not null) return extTokenMatch;

        // 5. Final substring fallback among remaining candidates
        string? formatName = !isCustomOrUnknown ? descriptor.FormatType.ToString() : null;
        var substringMatch = candidates.FirstOrDefault(p =>
            (shortCode is not null && p.FormatIdentifier.Contains(shortCode, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(formatName) && p.FormatIdentifier.Contains(formatName, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(primaryExtNoDot) && p.FormatIdentifier.Contains(primaryExtNoDot, StringComparison.OrdinalIgnoreCase)) ||
            cleanExtensions.Any(clean => p.FormatIdentifier.Contains(clean, StringComparison.OrdinalIgnoreCase)));

        return substringMatch;
    }

    private static string[] TokenizeIdentifier(string? identifier) =>
        string.IsNullOrWhiteSpace(identifier)
            ? []
            : identifier.Split(IdentifierSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
