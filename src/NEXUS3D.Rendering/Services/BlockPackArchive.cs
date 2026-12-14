using System.IO;

namespace NEXUS3D.Rendering.Services;

public static class BlockPackArchive
{
    public static string ExtractPack(string file)
    {
        using var archive = System.IO.Compression.ZipFile.OpenRead(file);
        var root = Directory.CreateTempSubdirectory("NexusPack-").FullName;
        long remaining = 1L << 30;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!System.Text.RegularExpressions.Regex.IsMatch(name,
                @"^(?:[^/]+/)*(?:assets/[^/]+/(?:blockstates|models|textures)/|textures/blocks/).+\.(?:png|json)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            if (name.Contains(':') || name.Split('/').Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.'))) continue;
            var output = Path.GetFullPath(Path.Combine(root, name));
            if (!output.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            remaining -= entry.Length;
            if (remaining < 0) throw new InvalidDataException("Dung lượng tài nguyên vượt 1 GiB.");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, output);
        }
        return root;
    }
}
