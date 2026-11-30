using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Astra.Api.Preview;

/// <summary>A package manifest (<c>{files: [{path, content}]}</c>) as a zip, with paths that cannot leave the archive. Pure.</summary>
public static class PackageZip
{
    public static byte[] Build(string manifestJson)
    {
        using var manifest = JsonDocument.Parse(manifestJson);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var f in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                var path = f.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains("..")) continue;
                var content = f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                using var w = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
                w.Write(content);
            }
        }
        return ms.ToArray();
    }
}
