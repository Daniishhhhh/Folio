using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace Folio.IntegrationTests;

/// <summary>
/// Validates WiX v4 installer definition and build script invariants:
/// valid XML/PowerShell syntax, perUser install scope, and preservation of user data (%LOCALAPPDATA%\FOLIO\) on uninstall (Task 5.2E).
/// </summary>
public sealed class InstallerPackagingTests
{
    [Fact]
    public void BuildInstallerScript_AndWxsXml_HaveValidSyntax_AndPreserveUserDataOnUninstall()
    {
        string repoRoot = LocateRepositoryRoot();
        string wxsPath = Path.Join(repoRoot, "installer", "Folio.Installer.wxs");
        string wixprojPath = Path.Join(repoRoot, "installer", "Folio.Installer.wixproj");
        string scriptPath = Path.Join(repoRoot, "installer", "build-installer.ps1");
        string licensePath = Path.Join(repoRoot, "installer", "License.rtf");

        Assert.True(File.Exists(wxsPath));
        Assert.True(File.Exists(wixprojPath));
        Assert.True(File.Exists(scriptPath));
        Assert.True(File.Exists(licensePath));

        // 1. Validate XML syntax cleanly (plus WixToolset project XML)
        XDocument wxsDoc = XDocument.Load(wxsPath);
        _ = XDocument.Load(wixprojPath);
        XNamespace wxsNs = "http://wixtoolset.org/schemas/v4/wxs";

        XElement package = Assert.Single(wxsDoc.Descendants(wxsNs + "Package"));
        Assert.Equal("FOLIO", (string?)package.Attribute("Name"));
        Assert.Equal("perUser", (string?)package.Attribute("Scope"));
        Assert.True(Guid.TryParse((string?)package.Attribute("UpgradeCode"), out _));

        // 2. Assert no RemoveFolder or RemoveFile element deletes %LOCALAPPDATA%\FOLIO user data.
        var removalNodes = wxsDoc
            .Descendants()
            .Where(e => e.Name.LocalName is "RemoveFolder" or "RemoveFile")
            .ToList();

        Assert.NotEmpty(removalNodes);
        foreach (XElement node in removalNodes)
        {
            string serialized = node.ToString(SaveOptions.DisableFormatting);
            Assert.DoesNotContain("LocalAppDataFolder", serialized, StringComparison.OrdinalIgnoreCase);

            string? dirAttr = (string?)node.Attribute("Directory");
            if (!string.IsNullOrEmpty(dirAttr))
            {
                // INSTALLFOLDER resides under LocalAppDataFolder/Programs/FOLIO, NOT LocalAppDataFolder/FOLIO.
                Assert.DoesNotContain("USERDATA", dirAttr, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Verify LocalAppDataFolder structure explicitly places INSTALLFOLDER inside Programs -> FOLIO.
        XElement localAppDataDir = Assert.Single(
            wxsDoc.Descendants(wxsNs + "StandardDirectory"),
            e => string.Equals((string?)e.Attribute("Id"), "LocalAppDataFolder", StringComparison.Ordinal));
        XElement programsDir = Assert.Single(localAppDataDir.Elements(wxsNs + "Directory"));
        Assert.Equal("Programs", (string?)programsDir.Attribute("Name"));
        XElement installDir = Assert.Single(programsDir.Elements(wxsNs + "Directory"));
        Assert.Equal("INSTALLFOLDER", (string?)installDir.Attribute("Id"));
        Assert.Equal("FOLIO", (string?)installDir.Attribute("Name"));

        // 3. Validate build-installer.ps1 syntax using PowerShell parser (no external installer build needed).
        string scriptText = File.ReadAllText(scriptPath);
        Assert.Contains("--self-contained true", scriptText, StringComparison.Ordinal);
        Assert.Contains("wix", scriptText, StringComparison.Ordinal);

        string psCommand = $"$errors = $null; [System.Management.Automation.Language.Parser]::ParseFile('{scriptPath.Replace("'", "''")}', [ref]$null, [ref]$errors) | Out-Null; if ($errors.Count -gt 0) {{ exit 1 }}";
        using Process? proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -Command \"{psCommand}\"",
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        });

        Assert.NotNull(proc);
        proc!.WaitForExit(15_000);
        Assert.Equal(0, proc.ExitCode);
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
