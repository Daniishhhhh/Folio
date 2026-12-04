using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Folio.Core;
using Folio.Security;
using Xunit;

namespace Folio.SecurityTests;

public sealed class PathGuardSecurityTests
{
    [Fact]
    public void TryResolveSafe_ResolvesAuthorisedFile_AndRejectsOutsideOrSiblingPrefix()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "FolioGuardTest_" + Guid.NewGuid().ToString("N"));
        string rootDir = Path.Join(baseDir, "Photos");
        string siblingDir = Path.Join(baseDir, "Photos2");
        string allowedFile = Path.Join(rootDir, "sub", "sample.jpg");
        string siblingFile = Path.Join(siblingDir, "evil.jpg");

        try
        {
            Directory.CreateDirectory(Path.Join(rootDir, "sub"));
            Directory.CreateDirectory(siblingDir);
            File.WriteAllBytes(allowedFile, [0xFF, 0xD8, 0xFF]);
            File.WriteAllBytes(siblingFile, [0x4D, 0x5A]);

            PathGuard rootInspector = new([]);
            Assert.True(rootInspector.TryInspectRootCandidate(rootDir, allowReparsePoints: false, out PathGuardResult rootResult));
            Assert.NotNull(rootResult.CanonicalPath);

            PathGuard guard = new([rootResult.CanonicalPath!]);

            Assert.True(guard.TryResolveSafe(allowedFile, out string canonical));
            Assert.True(guard.TryResolveSafe(allowedFile, allowReparsePoints: false, out PathGuardResult fileResult));
            Assert.NotNull(fileResult.Identity);
            Assert.True(fileResult.Identity!.VolumeSerialNumber > 0);
            Assert.True(fileResult.Identity.FileIndex > 0);
            Assert.Equal(3L, fileResult.Identity.ByteSize);
            Assert.Equal(canonical, fileResult.CanonicalPath);

            // Sibling directory sharing string prefix "Photos" must NEVER pass containment check
            Assert.False(guard.TryResolveSafe(siblingFile, allowReparsePoints: false, out PathGuardResult siblingResult));
            Assert.Equal(PathGuardError.OutsideAuthorisedRoots, siblingResult.Error);

            // Traversal, relative path, missing file, null bytes must fail gracefully without throwing
            Assert.False(guard.TryResolveSafe(Path.Join(rootDir, "..", "Photos2", "evil.jpg"), allowReparsePoints: false, out PathGuardResult traversalResult));
            Assert.Equal(PathGuardError.InvalidInput, traversalResult.Error);

            Assert.False(guard.TryResolveSafe("relative\\file.jpg", allowReparsePoints: false, out PathGuardResult relResult));
            Assert.Equal(PathGuardError.InvalidInput, relResult.Error);

            Assert.False(guard.TryResolveSafe(Path.Join(rootDir, "missing.jpg"), allowReparsePoints: false, out PathGuardResult missingResult));
            Assert.Equal(PathGuardError.NotFound, missingResult.Error);

            Assert.False(guard.TryResolveSafe(allowedFile + "\0.jpg", allowReparsePoints: false, out PathGuardResult nullByteResult));
            Assert.Equal(PathGuardError.InvalidInput, nullByteResult.Error);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TryResolveSafe_BlocksNtfsJunctionReparsePointByDefault()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "FolioJunctionTest_" + Guid.NewGuid().ToString("N"));
        string rootDir = Path.Join(baseDir, "Authorised");
        string outsideTarget = Path.Join(baseDir, "OutsideSecret");
        string junctionPath = Path.Join(rootDir, "EscapeLink");
        string secretFile = Path.Join(outsideTarget, "secret.txt");

        try
        {
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(outsideTarget);
            File.WriteAllText(secretFile, "sensitive");

            ProcessStartInfo psi = new()
            {
                FileName = "cmd.exe",
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(junctionPath);
            psi.ArgumentList.Add(outsideTarget);

            using Process? proc = Process.Start(psi);
            Assert.NotNull(proc);
            proc!.WaitForExit(10_000);
            Assert.Equal(0, proc.ExitCode);

            PathGuard rootInspector = new([]);
            Assert.True(rootInspector.TryInspectRootCandidate(rootDir, allowReparsePoints: false, out PathGuardResult rootResult));
            PathGuard guard = new([rootResult.CanonicalPath!]);

            Assert.False(guard.TryResolveSafe(junctionPath, allowReparsePoints: false, out PathGuardResult linkResult));
            Assert.Equal(PathGuardError.ReparsePointBlocked, linkResult.Error);

            // Even querying a file through the junction resolves via GetFinalPathNameByHandleW to OutsideSecret, failing OutsideAuthorisedRoots
            string fileThroughJunction = Path.Join(junctionPath, "secret.txt");
            Assert.False(guard.TryResolveSafe(fileThroughJunction, allowReparsePoints: false, out PathGuardResult escapeResult));
            Assert.Equal(PathGuardError.OutsideAuthorisedRoots, escapeResult.Error);
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath, recursive: false);
            }

            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CoreAndSecurityAssemblies_HaveZeroNetworkOrWebViewReferences()
    {
        Assembly[] assemblies = [typeof(CoreModule).Assembly, typeof(PathGuard).Assembly];
        string[] forbidden =
        [
            "System.Net.Http",
            "System.Net.Sockets",
            "System.Net.WebClient",
            "System.Net.Requests",
            "Microsoft.Web.WebView2"
        ];

        foreach (Assembly asm in assemblies)
        {
            AssemblyName[] refs = asm.GetReferencedAssemblies();
            foreach (string banned in forbidden)
            {
                Assert.DoesNotContain(refs, r => string.Equals(r.Name, banned, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
