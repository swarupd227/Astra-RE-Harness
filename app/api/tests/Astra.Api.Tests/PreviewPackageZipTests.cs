using System.IO.Compression;
using Astra.Api.Preview;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>The package a preview container fetches is the manifest as a zip, and nothing in it can leave the archive.</summary>
public class PreviewPackageZipTests
{
    [Fact]
    public void A_manifest_becomes_a_zip_of_its_files_and_unsafe_paths_are_dropped()
    {
        var bytes = PackageZip.Build("""
            {"files":[
              {"path":"backend/app/main.py","content":"app = 1\n"},
              {"path":"frontend/src/App.tsx","content":"x"},
              {"path":"../escape.py","content":"bad"},
              {"path":"/abs.py","content":"bad"},
              {"path":"","content":"bad"}]}
            """);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Equal(new[] { "backend/app/main.py", "frontend/src/App.tsx" }, zip.Entries.Select(e => e.FullName).OrderBy(n => n));
        using var r = new StreamReader(zip.GetEntry("backend/app/main.py")!.Open());
        Assert.Equal("app = 1\n", r.ReadToEnd());
    }
}
