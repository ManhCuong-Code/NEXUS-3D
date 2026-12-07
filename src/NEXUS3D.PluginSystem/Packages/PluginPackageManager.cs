using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using NEXUS3D.Plugin.SDK.Manifest;
using NEXUS3D.Plugin.SDK.Validation;
using NEXUS3D.Shared.Guards;
using NEXUS3D.Shared.Results;

namespace NEXUS3D.PluginSystem.Packages;

/// <summary>
/// Packaging result containing package metadata and cryptographic checksums.
/// </summary>
public sealed record PluginPackageResult(
    bool IsSuccess,
    string PackageFilePath,
    string Sha256Hash,
    PluginManifest? Manifest = null,
    string? ErrorMessage = null);

/// <summary>
/// Manages creating, extracting, and verifying secure `.nexusplugin` archive packages.
/// Strictly enforces Zip Slip and Path Traversal defense.
/// </summary>
public static class PluginPackageManager
{
    public const string PackageExtension = ".nexusplugin";
    public const string ManifestFileName = "manifest.json";

    /// <summary>
    /// Creates a `.nexusplugin` archive from a compiled plugin directory.
    /// </summary>
    public static PluginPackageResult PackPlugin(string pluginDirectory, string outputPackageFilePath)
    {
        Guard.NotNullOrWhiteSpace(pluginDirectory);
        Guard.NotNullOrWhiteSpace(outputPackageFilePath);

        if (!Directory.Exists(pluginDirectory))
        {
            return new PluginPackageResult(false, outputPackageFilePath, string.Empty, ErrorMessage: $"Plugin directory '{pluginDirectory}' does not exist.");
        }

        string manifestPath = Path.Combine(pluginDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new PluginPackageResult(false, outputPackageFilePath, string.Empty, ErrorMessage: $"Missing required '{ManifestFileName}' in '{pluginDirectory}'.");
        }

        PluginManifest manifest;
        try
        {
            string manifestJson = File.ReadAllText(manifestPath);
            manifest = JsonSerializer.Deserialize<PluginManifest>(manifestJson)
                ?? throw new InvalidOperationException("Failed to deserialize manifest.json");

            var validation = PluginManifestValidator.Validate(manifest);
            if (!validation.IsValid)
            {
                return new PluginPackageResult(false, outputPackageFilePath, string.Empty, ErrorMessage: $"Manifest validation failed: {validation.Issues.First().Message}");
            }
        }
        catch (Exception ex)
        {
            return new PluginPackageResult(false, outputPackageFilePath, string.Empty, ErrorMessage: $"Error reading manifest: {ex.Message}");
        }

        string outDir = Path.GetDirectoryName(Path.GetFullPath(outputPackageFilePath)) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outDir);

        if (File.Exists(outputPackageFilePath))
        {
            File.Delete(outputPackageFilePath);
        }

        try
        {
            ZipFile.CreateFromDirectory(pluginDirectory, outputPackageFilePath, CompressionLevel.Optimal, includeBaseDirectory: false);
            string hash = ComputeFileSha256(outputPackageFilePath);
            return new PluginPackageResult(true, outputPackageFilePath, hash, Manifest: manifest);
        }
        catch (Exception ex)
        {
            return new PluginPackageResult(false, outputPackageFilePath, string.Empty, ErrorMessage: $"Failed creating package archive: {ex.Message}");
        }
    }

    /// <summary>
    /// Unpacks and validates a `.nexusplugin` archive to a target directory.
    /// Defends against Zip Slip and directory traversal vulnerabilities.
    /// </summary>
    public static OperationResult<PluginManifest> UnpackPlugin(
        string packageFilePath,
        string targetPluginDirectory,
        bool overwrite = true)
    {
        Guard.NotNullOrWhiteSpace(packageFilePath);
        Guard.NotNullOrWhiteSpace(targetPluginDirectory);

        if (!File.Exists(packageFilePath))
        {
            return OperationResult<PluginManifest>.Failure("PACKAGE_NOT_FOUND", $"Package file '{packageFilePath}' not found.");
        }

        string fullTargetDir = Path.GetFullPath(targetPluginDirectory);
        if (!fullTargetDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            fullTargetDir += Path.DirectorySeparatorChar;
        }

        Directory.CreateDirectory(fullTargetDir);

        try
        {
            using var archive = ZipFile.OpenRead(packageFilePath);

            // Pre-validation: Verify all entries are safe against Zip Slip
            foreach (var entry in archive.Entries)
            {
                string destinationPath = Path.GetFullPath(Path.Combine(fullTargetDir, entry.FullName));

                if (!destinationPath.StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SecurityException($"Zip Slip detected: Entry '{entry.FullName}' targets outside the destination directory '{fullTargetDir}'.");
                }
            }

            // Extract all entries safely
            foreach (var entry in archive.Entries)
            {
                string destinationPath = Path.GetFullPath(Path.Combine(fullTargetDir, entry.FullName));

                // If entry is a directory
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                string entryDir = Path.GetDirectoryName(destinationPath)!;
                Directory.CreateDirectory(entryDir);

                entry.ExtractToFile(destinationPath, overwrite);
            }

            // Read and validate manifest.json
            string manifestPath = Path.Combine(fullTargetDir, ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                return OperationResult<PluginManifest>.Failure("MANIFEST_MISSING", $"Package does not contain '{ManifestFileName}'.");
            }

            string manifestJson = File.ReadAllText(manifestPath);
            var manifest = JsonSerializer.Deserialize<PluginManifest>(manifestJson);
            if (manifest is null)
            {
                return OperationResult<PluginManifest>.Failure("MANIFEST_CORRUPT", "Could not parse manifest.json.");
            }

            var validation = PluginManifestValidator.Validate(manifest);
            if (!validation.IsValid)
            {
                return OperationResult<PluginManifest>.Failure(
                    validation.Issues.First().Code,
                    $"Manifest validation failed: {validation.Issues.First().Message}");
            }

            // Verify checksum if manifest declares one
            if (!string.IsNullOrWhiteSpace(manifest.Sha256Checksum))
            {
                string actualPackageHash = ComputeFileSha256(packageFilePath);
                if (!string.Equals(actualPackageHash, manifest.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    return OperationResult<PluginManifest>.Failure(
                        "CHECKSUM_MISMATCH",
                        $"SHA-256 checksum mismatch. Expected: {manifest.Sha256Checksum}, Actual: {actualPackageHash}.");
                }
            }

            return OperationResult<PluginManifest>.Success(manifest);
        }
        catch (SecurityException secEx)
        {
            // Clean up extracted files on security error
            TryDeleteDirectory(fullTargetDir);
            return OperationResult<PluginManifest>.Failure("SECURITY_VIOLATION", secEx.Message);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(fullTargetDir);
            return OperationResult<PluginManifest>.Failure("UNPACK_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Computes lowercase hex SHA-256 checksum of any file.
    /// </summary>
    public static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var sha256 = SHA256.Create();
        byte[] hash = sha256.ComputeHash(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Suppress cleanup failure
        }
    }
}

