using System.Buffers;
using System.Text;
using System.Text.Json;
using NEXUS3D.Domain.Enums;

namespace NEXUS3D.Formats.Abstractions;

/// <summary>
/// Bounded, streaming structural JSON sniffer distinguishing Bedrock Geometry, Voxel JSON,
/// and ambiguous/unrecognized JSON without full DOM allocation or 4 KB truncation bugs.
/// </summary>
public static class JsonModelFormatSniffer
{
    public const long DefaultMaxBytes = 4L * 1024L * 1024L;
    private const int InitialChunkSize = 16 * 1024;

    /// <summary>
    /// Returns <c>true</c> only when the filename/extension is a plain <c>.json</c> file
    /// (not <c>.geo.json</c> and not <c>.voxel.json</c>).
    /// </summary>
    public static bool IsPlainJsonExtension(string? filePathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(filePathOrExtension))
        {
            return false;
        }

        string trimmed = filePathOrExtension.Trim();
        return Path.GetExtension(trimmed).Equals(".json", StringComparison.OrdinalIgnoreCase)
            && !trimmed.EndsWith(".geo.json", StringComparison.OrdinalIgnoreCase)
            && !trimmed.EndsWith(".voxel.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Inspects a JSON file on disk up to <paramref name="maxBytes"/> and returns
    /// <see cref="ModelFormatType.BedrockGeometry"/>, <see cref="ModelFormatType.VoxelJson"/>,
    /// or <see cref="ModelFormatType.Unknown"/>.
    /// </summary>
    public static ModelFormatType DetectFromFile(string? filePath, long maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return ModelFormatType.Unknown;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: InitialChunkSize);
            return DetectFromStream(fs, maxBytes);
        }
        catch
        {
            return ModelFormatType.Unknown;
        }
    }

    /// <summary>
    /// Inspects a JSON stream up to <paramref name="maxBytes"/> without disposing the stream.
    /// Restores <see cref="Stream.Position"/> in a <c>finally</c> block when <see cref="Stream.CanSeek"/> is <c>true</c>.
    /// </summary>
    public static ModelFormatType DetectFromStream(Stream stream, long maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (maxBytes <= 0)
        {
            maxBytes = DefaultMaxBytes;
        }

        long originalPosition = stream.CanSeek ? stream.Position : 0;

        try
        {
            byte[] initialBuffer = new byte[InitialChunkSize];
            int firstRead = ReadAtMost(stream, initialBuffer, 0, (int)Math.Min(initialBuffer.Length, maxBytes));
            if (firstRead <= 0)
            {
                return ModelFormatType.Unknown;
            }

            // Detect UTF-16 LE / UTF-16 BE BOM and transcode bounded prefix to UTF-8 if needed
            if (firstRead >= 2 &&
                ((initialBuffer[0] == 0xFF && initialBuffer[1] == 0xFE) ||
                 (initialBuffer[0] == 0xFE && initialBuffer[1] == 0xFF)))
            {
                bool isLittleEndian = initialBuffer[0] == 0xFF;
                Encoding sourceEncoding = isLittleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;

                using var utf16Ms = new MemoryStream();
                utf16Ms.Write(initialBuffer, 2, firstRead - 2);
                long remainingCap = maxBytes - firstRead;
                if (remainingCap > 0)
                {
                    byte[] copyBuf = new byte[InitialChunkSize];
                    while (remainingCap > 0)
                    {
                        int toRead = (int)Math.Min(copyBuf.Length, remainingCap);
                        int n = stream.Read(copyBuf, 0, toRead);
                        if (n <= 0)
                        {
                            break;
                        }
                        utf16Ms.Write(copyBuf, 0, n);
                        remainingCap -= n;
                    }
                }

                string decoded = sourceEncoding.GetString(utf16Ms.GetBuffer(), 0, (int)utf16Ms.Length);
                byte[] utf8Bytes = Encoding.UTF8.GetBytes(decoded);
                using var utf8Ms = new MemoryStream(utf8Bytes, writable: false);
                return SniffUtf8Stream(utf8Ms, utf8Bytes.Length, initialPrefetch: null, initialCount: 0);
            }

            // Strip UTF-8 BOM if present
            int startOffset = 0;
            if (firstRead >= 3 && initialBuffer[0] == 0xEF && initialBuffer[1] == 0xBB && initialBuffer[2] == 0xBF)
            {
                startOffset = 3;
            }

            int effectiveCount = firstRead - startOffset;
            if (startOffset > 0 && effectiveCount > 0)
            {
                Buffer.BlockCopy(initialBuffer, startOffset, initialBuffer, 0, effectiveCount);
            }

            return SniffUtf8Stream(stream, maxBytes - firstRead, initialBuffer, effectiveCount);
        }
        catch
        {
            return ModelFormatType.Unknown;
        }
        finally
        {
            if (stream.CanSeek)
            {
                stream.Position = originalPosition;
            }
        }
    }

    private static ModelFormatType SniffUtf8Stream(
        Stream stream,
        long remainingBudget,
        byte[]? initialPrefetch,
        int initialCount)
    {
        byte[] buffer = initialPrefetch ?? new byte[InitialChunkSize];
        int buffered = initialCount;
        bool reachedEnd = false;

        if (initialPrefetch is null)
        {
            int toRead = (int)Math.Min(buffer.Length, remainingBudget);
            if (toRead > 0)
            {
                int n = ReadAtMost(stream, buffer, 0, toRead);
                buffered = n;
                remainingBudget -= n;
                if (n < toRead || remainingBudget <= 0)
                {
                    reachedEnd = n == 0 || remainingBudget <= 0;
                }
            }
            else
            {
                reachedEnd = true;
            }
        }
        else if (remainingBudget <= 0)
        {
            reachedEnd = true;
        }

        var state = new JsonReaderState(new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            MaxDepth = 128
        });

        int depth = 0;
        bool rootChecked = false;
        string? pendingTopLevelProperty = null;

        bool hasFormatVersionString = false;
        bool hasBonesArray = false;
        bool hasGridObject = false;
        bool hasElementsArray = false;
        bool hasVoxelsArray = false;
        bool hasParent = false;
        bool hasTextures = false;
        bool hasPalette = false;
        bool hasDimensions = false;
        bool hasVoxelSize = false;
        bool hasAmbientOcclusion = false;

        try
        {
            while (true)
            {
                var reader = new Utf8JsonReader(buffer.AsSpan(0, buffered), isFinalBlock: reachedEnd, state);
                bool completedRoot = false;

                while (reader.Read())
                {
                    if (!rootChecked)
                    {
                        rootChecked = true;
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            return ModelFormatType.Unknown;
                        }

                        depth = 1;
                        continue;
                    }

                    if (pendingTopLevelProperty is not null)
                    {
                        string propName = pendingTopLevelProperty;
                        pendingTopLevelProperty = null;

                        if (propName.Equals("minecraft:geometry", StringComparison.OrdinalIgnoreCase) &&
                            reader.TokenType == JsonTokenType.StartArray)
                        {
                            return ModelFormatType.BedrockGeometry;
                        }

                        if (propName.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase) &&
                            reader.TokenType == JsonTokenType.StartObject)
                        {
                            return ModelFormatType.BedrockGeometry;
                        }

                        if (propName.Equals("format", StringComparison.OrdinalIgnoreCase) &&
                            reader.TokenType == JsonTokenType.String)
                        {
                            string? fmt = reader.GetString();
                            if (string.Equals(fmt, "nexus:voxel_grid_v1", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fmt, "nexus-voxel-v1", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fmt, "voxel:sparse_array", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fmt, "minecraft:block_model_cuboids", StringComparison.OrdinalIgnoreCase))
                            {
                                return ModelFormatType.VoxelJson;
                            }
                        }

                        if (propName.Equals("format_version", StringComparison.OrdinalIgnoreCase) &&
                            reader.TokenType == JsonTokenType.String)
                        {
                            hasFormatVersionString = true;
                        }
                        else if (propName.Equals("bones", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartArray)
                        {
                            hasBonesArray = true;
                        }
                        else if (propName.Equals("grid", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartObject)
                        {
                            hasGridObject = true;
                        }
                        else if (propName.Equals("elements", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartArray)
                        {
                            hasElementsArray = true;
                        }
                        else if (propName.Equals("voxels", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartArray)
                        {
                            hasVoxelsArray = true;
                        }
                        else if (propName.Equals("parent", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.String)
                        {
                            hasParent = true;
                        }
                        else if (propName.Equals("textures", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartObject)
                        {
                            hasTextures = true;
                        }
                        else if (propName.Equals("palette", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                        {
                            hasPalette = true;
                        }
                        else if (propName.Equals("dimensions", StringComparison.OrdinalIgnoreCase) &&
                                 reader.TokenType == JsonTokenType.StartObject)
                        {
                            hasDimensions = true;
                        }
                        else if (propName.Equals("voxel_size", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVoxelSize = true;
                        }
                        else if (propName.Equals("ambientocclusion", StringComparison.OrdinalIgnoreCase))
                        {
                            hasAmbientOcclusion = true;
                        }

                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            depth++;
                        }

                        continue;
                    }

                    if (depth == 1 && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        pendingTopLevelProperty = reader.GetString();
                    }
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        depth++;
                    }
                    else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    {
                        depth--;
                        if (depth <= 0)
                        {
                            completedRoot = true;
                            break;
                        }
                    }
                }

                if (completedRoot || reachedEnd)
                {
                    break;
                }

                state = reader.CurrentState;
                int consumed = (int)reader.BytesConsumed;
                int leftover = buffered - consumed;

                if (consumed > 0 && leftover > 0)
                {
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                }

                buffered = leftover;

                if (buffered == buffer.Length)
                {
                    if (remainingBudget <= 0 || buffer.Length >= DefaultMaxBytes)
                    {
                        break;
                    }

                    int newSize = (int)Math.Min((long)buffer.Length * 2, DefaultMaxBytes);
                    Array.Resize(ref buffer, newSize);
                }

                if (remainingBudget <= 0)
                {
                    reachedEnd = true;
                    continue;
                }

                int space = buffer.Length - buffered;
                int toRead = (int)Math.Min(space, remainingBudget);
                int read = ReadAtMost(stream, buffer, buffered, toRead);
                buffered += read;
                remainingBudget -= read;

                if (read == 0 || remainingBudget <= 0)
                {
                    reachedEnd = true;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to evaluate any top-level signals already collected before syntax/truncation error.
        }

        if (hasFormatVersionString && hasBonesArray && !hasElementsArray && !hasVoxelsArray && !hasGridObject)
        {
            return ModelFormatType.BedrockGeometry;
        }

        if (hasGridObject ||
            hasElementsArray ||
            hasVoxelsArray ||
            (hasParent && hasTextures) ||
            (hasPalette && hasDimensions) ||
            hasVoxelSize ||
            hasAmbientOcclusion)
        {
            return ModelFormatType.VoxelJson;
        }

        return ModelFormatType.Unknown;
    }

    private static int ReadAtMost(Stream stream, byte[] buffer, int offset, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int n = stream.Read(buffer, offset + totalRead, count - totalRead);
            if (n <= 0)
            {
                break;
            }

            totalRead += n;
        }

        return totalRead;
    }
}
