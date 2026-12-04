using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Xunit;

namespace Folio.SecurityTests;

/// <summary>
/// Static and IL security boundary verification enforcing Sprint 4 Conflict 1 &amp; DATA-03/SEC-03 rulings:
/// scoped HttpClient/File.Delete callsites, zero File.Move in executor, and zero overwrite copies.
/// </summary>
public sealed class Sprint4SecurityAuditTests
{
    private static readonly Regex HttpClientUsagePattern = new(@"\b" + "HttpClient" + @"\b", RegexOptions.Compiled);
    private static readonly Regex FileMoveUsagePattern = new(@"\b" + "File" + @"\.Move\s*\(", RegexOptions.Compiled);
    private static readonly Regex FileCopyOverwriteTruePattern = new(@"\b" + "File" + @"\.Copy\s*\([^)]*overwrite\s*:\s*true", RegexOptions.Compiled);

    [Fact]
    public void HttpClientUsageAcrossEntireRepo_PermittedOnlyInModelDownloadService()
    {
        string repoRoot = LocateRepositoryRoot();
        List<string> unexpectedCallsites = [];

        foreach (string file in EnumerateSourceFiles(repoRoot))
        {
            string relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            if (relative.Equals("tests/Folio.SecurityTests/Sprint4SecurityAuditTests.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.Equals("src/Folio.Inference/ModelDownloadService.cs", StringComparison.OrdinalIgnoreCase))
            {
                string content = File.ReadAllText(file);
                Assert.Contains("#pragma warning disable RS0030", content, StringComparison.Ordinal);
                continue;
            }

            string text = File.ReadAllText(file);
            if (HttpClientUsagePattern.IsMatch(text))
            {
                unexpectedCallsites.Add(relative);
            }
        }

        Assert.Empty(unexpectedCallsites);
    }

    [Fact]
    public void FileDeleteUsageAcrossSrc_PermittedOnlyInThreeAuditedFilesWithPragma()
    {
        string repoRoot = LocateRepositoryRoot();
        HashSet<string> allowedFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "src/Folio.Inference/ModelDownloadService.cs",
            "src/Folio.Organisation/OrganisationBatchExecutor.cs",
            "src/Folio.Organisation/UndoService.cs",
        };

        List<string> unexpectedCallsites = [];

        foreach (string file in EnumerateSourceFiles(Path.Join(repoRoot, "src")))
        {
            string relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string content = File.ReadAllText(file);

            if (allowedFiles.Contains(relative))
            {
                Assert.Contains("#pragma warning disable RS0030", content, StringComparison.Ordinal);
                continue;
            }

            if (content.Contains("File.Delete(", StringComparison.Ordinal) ||
                content.Contains("FileInfo.Delete(", StringComparison.Ordinal))
            {
                unexpectedCallsites.Add(relative);
            }
        }

        Assert.Empty(unexpectedCallsites);
    }

    [Fact]
    public void OrganisationBatchExecutor_HasZeroFileMoveAndZeroOverwriteTrue()
    {
        string repoRoot = LocateRepositoryRoot();
        string executorPath = Path.Join(repoRoot, "src", "Folio.Organisation", "OrganisationBatchExecutor.cs");
        string executorCode = File.ReadAllText(executorPath);

        Assert.False(FileMoveUsagePattern.IsMatch(executorCode), "File.Move must never appear in OrganisationBatchExecutor.");
        Assert.False(FileCopyOverwriteTruePattern.IsMatch(executorCode), "overwrite: true is strictly prohibited.");

        foreach (string file in EnumerateSourceFiles(Path.Join(repoRoot, "src")))
        {
            string content = File.ReadAllText(file);
            Assert.False(
                FileCopyOverwriteTruePattern.IsMatch(content),
                $"Found prohibited overwrite: true in {Path.GetRelativePath(repoRoot, file)}");
        }
    }

    [Fact]
    public void NonInferenceProductionAssemblies_HaveZeroSystemNetHttpIlReferences()
    {
        string repoRoot = LocateRepositoryRoot();
        string[] protectedAssemblyNames =
        [
            "Folio.Core.dll",
            "Folio.Security.dll",
            "Folio.Persistence.dll",
            "Folio.Scanning.dll",
            "Folio.MediaInspect.dll",
            "Folio.MediaWorker.dll",
            "Folio.Organisation.dll",
            "Folio.App.dll",
        ];

        foreach (string dllName in protectedAssemblyNames)
        {
            string? resolved = FindBuiltDll(repoRoot, dllName);
            Assert.False(string.IsNullOrEmpty(resolved), $"Could not locate built binary '{dllName}'.");

            using FileStream fs = new(resolved!, FileMode.Open, FileAccess.Read, FileShare.Read);
            using PEReader pe = new(fs);
            MetadataReader mr = pe.GetMetadataReader();

            foreach (AssemblyReferenceHandle handle in mr.AssemblyReferences)
            {
                string refName = mr.GetString(mr.GetAssemblyReference(handle).Name);
                Assert.False(
                    refName.StartsWith("System.Net.Http", StringComparison.OrdinalIgnoreCase),
                    $"Prohibited System.Net.Http reference '{refName}' found in '{dllName}'.");
            }
        }
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return file;
        }
    }

    private static string? FindBuiltDll(string repoRoot, string dllName)
    {
        foreach (string file in Directory.EnumerateFiles(Path.Join(repoRoot, "src"), dllName, SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return null;
    }

    private static string LocateRepositoryRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Join(dir, "Folio.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate Folio.sln from test output directory.");
    }
}
