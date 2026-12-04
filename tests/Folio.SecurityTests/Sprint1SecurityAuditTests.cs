using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Folio.Core;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Xunit;

namespace Folio.SecurityTests;

public sealed class Sprint1SecurityAuditTests
{
    private static readonly string[] ForbiddenAssemblies =
    [
        "System.Net.Http",
        "System.Net.Sockets",
        "System.Net.WebClient",
        "System.Net.Requests",
        "Microsoft.Web.WebView2"
    ];

    [Fact]
    public void AllSprint1Libraries_HaveZeroNetworkOrWebViewReferences()
    {
        Assembly[] assemblies =
        [
            typeof(CoreModule).Assembly,
            typeof(PathGuard).Assembly,
            typeof(DatabaseMigrator).Assembly,
            typeof(FolderScannerService).Assembly
        ];

        foreach (Assembly asm in assemblies)
        {
            AssemblyName[] refs = asm.GetReferencedAssemblies();
            foreach (string banned in ForbiddenAssemblies)
            {
                Assert.DoesNotContain(refs, r => string.Equals(r.Name, banned, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void FolioAppAssembly_HasZeroNetworkOrWebViewIlReferences()
    {
        string repoRoot = LocateRepositoryRoot();
        string[] candidateDlls =
        [
            Path.Join(repoRoot, "src", "Folio.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "Folio.App.dll"),
            Path.Join(repoRoot, "src", "Folio.App", "bin", "x64", "Debug", "net10.0-windows10.0.19041.0", "Folio.App.dll")
        ];

        string? appDll = null;
        foreach (string path in candidateDlls)
        {
            if (File.Exists(path))
            {
                appDll = path;
                break;
            }
        }

        Assert.NotNull(appDll);

        using FileStream stream = new(appDll!, FileMode.Open, FileAccess.Read, FileShare.Read);
        using PEReader peReader = new(stream);
        MetadataReader metadataReader = peReader.GetMetadataReader();

        foreach (AssemblyReferenceHandle handle in metadataReader.AssemblyReferences)
        {
            AssemblyReference reference = metadataReader.GetAssemblyReference(handle);
            string refName = metadataReader.GetString(reference.Name);
            foreach (string banned in ForbiddenAssemblies)
            {
                Assert.False(
                    refName.StartsWith(banned, StringComparison.OrdinalIgnoreCase),
                    $"Unexpected forbidden assembly reference '{refName}' in Folio.App.dll.");
            }
        }
    }

    [Fact]
    public void ApplicationManifests_EnforceAsInvokerWithoutAdminElevation()
    {
        string repoRoot = LocateRepositoryRoot();
        string[] manifests =
        [
            Path.Join(repoRoot, "src", "Folio.App", "app.manifest"),
            Path.Join(repoRoot, "src", "Folio.MediaWorker", "app.manifest")
        ];

        foreach (string manifestPath in manifests)
        {
            Assert.True(File.Exists(manifestPath));
            string xml = File.ReadAllText(manifestPath);
            Assert.Contains("level=\"asInvoker\"", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("requireAdministrator", xml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("highestAvailable", xml, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Join(dir.FullName, "Folio.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Folio.sln repository root.");
    }
}
