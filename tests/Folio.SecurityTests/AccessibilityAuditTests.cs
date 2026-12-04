using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Folio.Core;
using Xunit;

namespace Folio.SecurityTests;

/// <summary>
/// Static UIA/accessibility, typography, toolbar tab-order, reduced-motion, and organision-gate
/// verification across XAML and ViewModel sources (Task 5.5B, Rules.md UI-01, UI-03, UI-05).
/// </summary>
public sealed class AccessibilityAuditTests
{
    private static readonly XNamespace XamlAutomationNs = "using:Microsoft.UI.Xaml.Automation";
    private static readonly HashSet<string> InteractiveControlNames = new(StringComparer.Ordinal)
    {
        "Button",
        "CheckBox",
        "RadioButton",
        "TextBox",
        "ItemsRepeater",
    };

    [Fact]
    public void ControlsXaml_AllInteractiveElements_HaveAutomationNameOrLabeledBy()
    {
        string repoRoot = LocateRepositoryRoot();
        string controlsDir = Path.Join(repoRoot, "src", "Folio.App", "Controls");
        string[] xamlFiles = Directory.GetFiles(controlsDir, "*.xaml", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(xamlFiles);

        List<string> missing = [];
        foreach (string xamlFile in xamlFiles)
        {
            XDocument doc = XDocument.Load(xamlFile, LoadOptions.SetLineInfo);
            string relative = Path.GetRelativePath(repoRoot, xamlFile).Replace('\\', '/');

            foreach (XElement el in doc.Descendants())
            {
                if (!InteractiveControlNames.Contains(el.Name.LocalName))
                {
                    continue;
                }

                string? autoName = FindAutomationAttribute(el, "AutomationProperties.Name");
                string? labeledBy = FindAutomationAttribute(el, "AutomationProperties.LabeledBy");

                if (string.IsNullOrWhiteSpace(autoName) && string.IsNullOrWhiteSpace(labeledBy))
                {
                    int line = (el as System.Xml.IXmlLineInfo)?.LineNumber ?? 0;
                    missing.Add($"{relative}:{line} <{el.Name.LocalName}>");
                }
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void AllAppXamlFiles_EnforceMinimumFontSizeEleven()
    {
        string repoRoot = LocateRepositoryRoot();
        string appDir = Path.Join(repoRoot, "src", "Folio.App");
        string[] xamlFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories);
        Assert.NotEmpty(xamlFiles);

        var fontRegex = new Regex(@"FontSize\s*=\s*""([0-9]+(?:\.[0-9]+)?)""", RegexOptions.Compiled);
        List<string> violations = [];

        foreach (string file in xamlFiles)
        {
            string relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string content = File.ReadAllText(file);
            foreach (Match match in fontRegex.Matches(content))
            {
                if (double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double size) &&
                    size < 11.0)
                {
                    violations.Add($"{relative}: FontSize=\"{match.Groups[1].Value}\"");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void ToolbarControl_HasSequentialExplicitTabIndexOnAllToolbarButtonsIncludingAbout()
    {
        string repoRoot = LocateRepositoryRoot();
        string toolbarPath = Path.Join(repoRoot, "src", "Folio.App", "Controls", "ToolbarControl.xaml");
        XDocument doc = XDocument.Load(toolbarPath);

        List<XElement> buttons = doc.Descendants().Where(e => e.Name.LocalName == "Button").ToList();
        Assert.True(buttons.Count >= 6, $"Expected at least 6 toolbar buttons (5 core actions + About), found {buttons.Count}.");

        List<int> tabIndices = [];
        bool hasAboutButton = false;

        foreach (XElement btn in buttons)
        {
            string? tabAttr = (string?)btn.Attribute("TabIndex");
            Assert.True(int.TryParse(tabAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tabIndex),
                $"Toolbar button '{(string?)btn.Attribute("Content")}' is missing integer TabIndex.");

            tabIndices.Add(tabIndex);

            string? nameAttr = FindAutomationAttribute(btn, "AutomationProperties.Name");
            Assert.False(string.IsNullOrWhiteSpace(nameAttr));
            if (string.Equals(nameAttr, "About FOLIO", StringComparison.Ordinal))
            {
                hasAboutButton = true;
            }
        }

        Assert.True(hasAboutButton, "ToolbarControl.xaml must expose an About FOLIO trigger button.");
        List<int> sorted = [.. tabIndices.OrderBy(x => x)];
        for (int i = 0; i < sorted.Count; i++)
        {
            Assert.Equal(i + 1, sorted[i]);
        }
    }

    [Fact]
    public void AboutDialog_DoesNotHardcodeVersionStringInXaml_AndFormatsAssemblyVersion()
    {
        string repoRoot = LocateRepositoryRoot();
        string aboutXaml = File.ReadAllText(Path.Join(repoRoot, "src", "Folio.App", "Controls", "AboutDialog.xaml"));

        Assert.DoesNotContain("v1.0.0", aboutXaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VersionHeading", aboutXaml, StringComparison.Ordinal);

        string formatted = AppMetadata.FormatVersionHeading(typeof(AppMetadata).Assembly);
        Assert.StartsWith("FOLIO v", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void ReducedMotionAndOrganiseGatingInvariants_RemainEnforced()
    {
        string repoRoot = LocateRepositoryRoot();
        string mainVm = File.ReadAllText(Path.Join(repoRoot, "src", "Folio.App", "ViewModels", "MainViewModel.cs"));

        Assert.Contains("!IsScanning", mainVm, StringComparison.Ordinal);
        Assert.Contains("!IsClassificationRunning", mainVm, StringComparison.Ordinal);
        Assert.Contains("!_isOrganising", mainVm, StringComparison.Ordinal);
        Assert.Contains("_hasCompletedDuplicateDetection", mainVm, StringComparison.Ordinal);
        Assert.Contains("!IsDemoMode", mainVm, StringComparison.Ordinal);

        FlightPlanResult<int> suppressed = FlightAnimationLogic.PartitionBatch([1, 2, 3, 4], animationsEnabled: false);
        Assert.Empty(suppressed.AnimatedItems);
        Assert.Equal(4, suppressed.CoalescedItems.Count);
    }

    private static string? FindAutomationAttribute(XElement element, string prefixedAttributeName)
    {
        string localName = prefixedAttributeName.Contains('.', StringComparison.Ordinal)
            ? prefixedAttributeName.Split('.')[1]
            : prefixedAttributeName;

        foreach (XAttribute attr in element.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, prefixedAttributeName, StringComparison.Ordinal) ||
                (attr.Name.Namespace == XamlAutomationNs && string.Equals(attr.Name.LocalName, localName, StringComparison.Ordinal)))
            {
                return attr.Value;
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
