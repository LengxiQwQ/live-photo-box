using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LivePhotoBox.Services;
using LivePhotoBox.Views;

namespace LivePhotoBox.Diagnostics;

/// <summary>
/// Offscreen visual screenshot & visual-tree layout/button auditor.
/// Renders every page of MainWindow into real PNG screenshots via Avalonia RenderTargetBitmap
/// (without ever showing a foreground window or stealing desktop focus) and inspects the live
/// visual tree for dead buttons, zero-sized controls, clipped bounds, sibling overlaps, and
/// inconsistent button heights.
/// </summary>
internal static class UiVisualAuditor
{
    public static int Run()
    {
        string? repoRoot = PocSampleResolver.FindRepoRoot();
        if (repoRoot == null)
        {
            Console.Error.WriteLine("[UI Audit] FAIL: Could not locate repo root.");
            return 2;
        }

        string outDir = Environment.GetEnvironmentVariable("LPB_UI_AUDIT_OUTPUT") ??
            Path.Combine(repoRoot, ".ai-tmp", "workspace", "ui-audit");
        Directory.CreateDirectory(outDir);

        Program.BuildAvaloniaApp().SetupWithoutStarting();

        var report = new StringBuilder();
        report.AppendLine("# Live Photo Box UI Visual & Layout Audit Report");
        report.AppendLine();
        report.AppendLine($"- Timestamp: `{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}`");
        report.AppendLine($"- Output directory: `{outDir}`");
        report.AppendLine();

        int totalDeadButtons = 0;
        int totalOverlaps = 0;
        int totalClipped = 0;
        int totalHoverBleeds = 0;
        List<string> staticViolations = AuditStaticSourceHygiene(repoRoot);
        int totalStaticViolations = staticViolations.Count;

        report.AppendLine("## Static XAML Hygiene Gate");
        if (staticViolations.Count == 0)
        {
            report.AppendLine("- Fractional `.5` FontSize occurrences: `0`");
            report.AppendLine("- Web-style `Cursor=\"Hand\"` occurrences: `0`");
        }
        else
        {
            foreach (string v in staticViolations)
                report.AppendLine($"- ❌ {v}");
        }
        report.AppendLine();

        var win = new MainWindow(isOffscreenAuditMode: true)
        {
            Width = 1222,
            Height = 731
        };
        win.EnableOffscreenAuditMode();
        win.Show();
        PumpUi();

        try
        {
            // Force Light theme first for clean audit baseline
            App.ApplyThemeIndex(1);
            ApplyOpaqueAuditBackdrop(win, isDark: false);

            var pages = new[] { "Home", "Edit", "Split", "Merge", "Repair", "History", "About", "Settings" };

            foreach (string tag in pages)
            {
                win.NavigateToTag(tag);
                LayoutWindow(win, 1222, 731);

                string pngPath = Path.Combine(outDir, $"light_{tag.ToLowerInvariant()}_top.png");
                CaptureWindow(win, pngPath, 1222, 731);

                var findings = AuditCurrentPage(win, tag);
                totalDeadButtons += findings.DeadButtons.Count;
                totalOverlaps += findings.Overlaps.Count;
                totalClipped += findings.Clipped.Count;
                totalHoverBleeds += findings.HoverBleeds.Count;

                AppendPageSection(report, $"Light / {tag} (1222x731)", pngPath, findings);

                // Also capture scrolled lower sections for scrollable pages
                if (tag is "Home" or "Settings" or "About" or "History")
                {
                    ScrollViewer? mainScroll = FindPrimaryScrollViewer(win);
                    if (mainScroll != null && mainScroll.Extent.Height > mainScroll.Viewport.Height + 60)
                    {
                        if (tag == "Home")
                        {
                            mainScroll.Offset = new Vector(0, 380);
                            LayoutWindow(win, 1222, 731);
                            CaptureWindow(win, Path.Combine(outDir, "light_home_cards.png"), 1222, 731);
                        }

                        double maxY = Math.Max(0, mainScroll.Extent.Height - mainScroll.Viewport.Height);
                        mainScroll.Offset = new Vector(0, maxY * 0.5);
                        LayoutWindow(win, 1222, 731);
                        CaptureWindow(win, Path.Combine(outDir, $"light_{tag.ToLowerInvariant()}_mid.png"), 1222, 731);

                        mainScroll.Offset = new Vector(0, maxY);
                        LayoutWindow(win, 1222, 731);
                        CaptureWindow(win, Path.Combine(outDir, $"light_{tag.ToLowerInvariant()}_bot.png"), 1222, 731);

                        mainScroll.Offset = new Vector(0, 0);
                    }
                }

                // Capture GlobalLightbox open state once on Split populated page
                if (tag == "Home")
                {
                    string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
                    string[] sampleImgs = new[] { "oppo.jpg", "华为Mate80.heic", "苹果双文件.HEIC", "vivo.jpg" }
                        .Select(n => Path.Combine(corpusDir, n))
                        .Where(File.Exists)
                        .ToArray();
                    if (sampleImgs.Length > 0)
                    {
                        var items = sampleImgs.Select(p => new Models.LightboxItem { ImagePath = p, IsLivePhoto = true }).ToList();
                        _ = win.OpenLightboxAsync(items, 0);
                        WaitAndPump(2600);
                        LayoutWindow(win, 1222, 731);
                        CaptureWindow(win, Path.Combine(outDir, "light_lightbox_open.png"), 1222, 731);
                        win.FindControl<Controls.LightboxPreview>("GlobalLightbox")?.Close();
                        PumpUi();
                    }
                }

                // For SplitPage, also capture populated real-device scan state (collapsed & expanded diagnostics)
                if (tag == "Split" && win.FindControl<ContentControl>("PageHost")?.Content is SplitPage splitPage)
                {
                    string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
                    if (Directory.Exists(corpusDir))
                    {
                        _ = splitPage.ViewModel.ImportStorageItemsAsync([corpusDir], Array.Empty<string>(), replace: true);
                        WaitAndPump(4000);
                        LayoutWindow(win, 1222, 731);
                        string splitPopPng = Path.Combine(outDir, "light_split_populated.png");
                        CaptureWindow(win, splitPopPng, 1222, 731);

                        var splitPopFindings = AuditCurrentPage(win, "Split-Populated");
                        totalDeadButtons += splitPopFindings.DeadButtons.Count;
                        totalOverlaps += splitPopFindings.Overlaps.Count;
                        totalClipped += splitPopFindings.Clipped.Count;
                        totalHoverBleeds += splitPopFindings.HoverBleeds.Count;
                        AppendPageSection(report, "Light / Split Populated (1222x731)", splitPopPng, splitPopFindings);

                        // Capture explicit live :pointerover screenshot across TitleBar + Primary CTA + Secondary + Task Row Cell
                        CaptureHoverProofSheet(win, splitPage, Path.Combine(outDir, "light_split_hover_check.png"));

                        if (splitPage.ViewModel.HasScanDiagnostics)
                        {
                            splitPage.ViewModel.IsDiagnosticsExpanded = true;
                            WaitAndPump(1200);
                            LayoutWindow(win, 1222, 731);
                            string splitDiagPng = Path.Combine(outDir, "light_split_diagnostics.png");
                            CaptureWindow(win, splitDiagPng, 1222, 731);

                            var diagFindings = AuditCurrentPage(win, "Split-Diagnostics");
                            totalDeadButtons += diagFindings.DeadButtons.Count;
                            totalOverlaps += diagFindings.Overlaps.Count;
                            totalClipped += diagFindings.Clipped.Count;
                            totalHoverBleeds += diagFindings.HoverBleeds.Count;
                            AppendPageSection(report, "Light / Split Diagnostics Expanded (1222x731)", splitDiagPng, diagFindings);
                            splitPage.ViewModel.IsDiagnosticsExpanded = false;
                            PumpUi();
                        }
                    }
                }

                // For MergePage, capture populated real-device pairing scan state
                if (tag == "Merge" && win.FindControl<ContentControl>("PageHost")?.Content is MergePage mergePage)
                {
                    string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
                    if (Directory.Exists(corpusDir))
                    {
                        _ = mergePage.ViewModel.ImportStorageItemsAsync([corpusDir], Array.Empty<string>(), replace: true);
                        WaitAndPump(4000);
                        LayoutWindow(win, 1222, 731);
                        string mergePopPng = Path.Combine(outDir, "light_merge_populated.png");
                        CaptureWindow(win, mergePopPng, 1222, 731);

                        var mergePopFindings = AuditCurrentPage(win, "Merge-Populated");
                        totalDeadButtons += mergePopFindings.DeadButtons.Count;
                        totalOverlaps += mergePopFindings.Overlaps.Count;
                        totalClipped += mergePopFindings.Clipped.Count;
                        totalHoverBleeds += mergePopFindings.HoverBleeds.Count;
                        AppendPageSection(report, "Light / Merge Populated (1222x731)", mergePopPng, mergePopFindings);
                    }
                }

                // For RepairPage, capture populated real-device diagnostic scan state
                if (tag == "Repair" && win.FindControl<ContentControl>("PageHost")?.Content is RepairPage repairPage)
                {
                    string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
                    if (Directory.Exists(corpusDir))
                    {
                        _ = repairPage.ViewModel.ScanFolderDirectAsync(corpusDir);
                        WaitAndPump(4500);
                        LayoutWindow(win, 1222, 731);
                        string repairPopPng = Path.Combine(outDir, "light_repair_populated.png");
                        CaptureWindow(win, repairPopPng, 1222, 731);

                        var repairPopFindings = AuditCurrentPage(win, "Repair-Populated");
                        totalDeadButtons += repairPopFindings.DeadButtons.Count;
                        totalOverlaps += repairPopFindings.Overlaps.Count;
                        totalClipped += repairPopFindings.Clipped.Count;
                        totalHoverBleeds += repairPopFindings.HoverBleeds.Count;
                        AppendPageSection(report, "Light / Repair Populated (1222x731)", repairPopPng, repairPopFindings);
                    }
                }

                // For EditPage, load a real-device Live Photo sample and audit all 3 Inspector tabs + timeline edits
                if (tag == "Edit" && win.FindControl<ContentControl>("PageHost")?.Content is EditPage editPage)
                {
                    string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
                    string[] candidateSamples =
                    [
                        Path.Combine(corpusDir, "华为Mate80.heic"),
                        Path.Combine(corpusDir, "oppo.jpg"),
                        Path.Combine(corpusDir, "三星.heic")
                    ];
                    string? samplePath = candidateSamples.FirstOrDefault(File.Exists);
                    if (!string.IsNullOrEmpty(samplePath))
                    {
                        _ = editPage.ViewModel.OpenFilesAsync([samplePath]);
                        WaitAndPump(2600);
                        LayoutWindow(win, 1222, 731);
                        WaitAndPump(1800);

                        if (editPage.ViewModel.IsTimelinePlaying)
                        {
                            report.AppendLine("- **ERROR**: EditPage auto-played video on open (violates zero-autoplay rule).");
                        }

                        for (int tab = 0; tab < 3; tab++)
                        {
                            editPage.ViewModel.SelectedInspectorTabIndex = tab;
                            LayoutWindow(win, 1222, 731);
                            string tabPng = Path.Combine(outDir, $"light_edit_active_tab{tab}.png");
                            CaptureWindow(win, tabPng, 1222, 731);

                            var tabFindings = AuditCurrentPage(win, $"Edit-Tab{tab}");
                            totalDeadButtons += tabFindings.DeadButtons.Count;
                            totalOverlaps += tabFindings.Overlaps.Count;
                            totalClipped += tabFindings.Clipped.Count;
                            totalHoverBleeds += tabFindings.HoverBleeds.Count;
                            AppendPageSection(report, $"Light / Edit Active Tab {tab} (1222x731)", tabPng, tabFindings);
                        }

                        // Exercise V2 EDL clip trim visual overlays
                        editPage.ViewModel.SelectedInspectorTabIndex = 0;
                        if (editPage.ViewModel.Timeline.TimelineFrames.Count >= 6 &&
                            editPage.ViewModel.Timeline.EffectiveTimelineDurationUs > 500_000L)
                        {
                            long durUs = editPage.ViewModel.Timeline.EffectiveTimelineDurationUs;
                            editPage.ViewModel.Timeline.SeekEffectiveTimelineUs(durUs / 6);
                            editPage.ViewModel.Timeline.TrimClipStartToPlayhead();
                            editPage.ViewModel.Timeline.SeekEffectiveTimelineUs((editPage.ViewModel.Timeline.EffectiveTimelineDurationUs * 5) / 6);
                            editPage.ViewModel.Timeline.TrimClipEndToPlayhead();
                        }
                        WaitAndPump(800);
                        LayoutWindow(win, 1222, 731);
                        string editedPng = Path.Combine(outDir, "light_edit_timeline_edited.png");
                        CaptureWindow(win, editedPng, 1222, 731);
                        var editedFindings = AuditCurrentPage(win, "Edit-TimelineEdited");
                        totalDeadButtons += editedFindings.DeadButtons.Count;
                        totalOverlaps += editedFindings.Overlaps.Count;
                        totalClipped += editedFindings.Clipped.Count;
                        totalHoverBleeds += editedFindings.HoverBleeds.Count;
                        AppendPageSection(report, "Light / Edit Timeline EDL Trim (1222x731)", editedPng, editedFindings);

                        // Also audit Clip-Split + Active Selection Pill state (both 1222x731 and 900x600 narrow)
                        if (editPage.ViewModel.Timeline.EffectiveTimelineDurationUs > 400_000L)
                        {
                            editPage.ViewModel.Timeline.SeekEffectiveTimelineUs(editPage.ViewModel.Timeline.EffectiveTimelineDurationUs / 2);
                            if (editPage.ViewModel.Timeline.CanSplitAtPlayhead)
                            {
                                editPage.ViewModel.Timeline.SplitAtPlayhead();
                                WaitAndPump(300);
                                LayoutWindow(win, 1222, 731);
                                string clipSelPng = Path.Combine(outDir, "light_edit_timeline_clip_selected.png");
                                CaptureWindow(win, clipSelPng, 1222, 731);
                                var clipSelFindings = AuditCurrentPage(win, "Edit-ClipSelected");
                                totalDeadButtons += clipSelFindings.DeadButtons.Count;
                                totalOverlaps += clipSelFindings.Overlaps.Count;
                                totalClipped += clipSelFindings.Clipped.Count;
                                totalHoverBleeds += clipSelFindings.HoverBleeds.Count;
                                AppendPageSection(report, "Light / Edit Timeline Clip Selected (1222x731)", clipSelPng, clipSelFindings);

                                LayoutWindow(win, 900, 600);
                                string narrowSelPng = Path.Combine(outDir, "narrow_edit_clip_selected.png");
                                CaptureWindow(win, narrowSelPng, 900, 600);
                                var narrowSelFindings = AuditCurrentPage(win, "Edit-ClipSelected-Narrow");
                                totalDeadButtons += narrowSelFindings.DeadButtons.Count;
                                totalOverlaps += narrowSelFindings.Overlaps.Count;
                                totalClipped += narrowSelFindings.Clipped.Count;
                                totalHoverBleeds += narrowSelFindings.HoverBleeds.Count;
                                AppendPageSection(report, "Narrow / Edit Timeline Clip Selected (900x600)", narrowSelPng, narrowSelFindings);

                                LayoutWindow(win, 1222, 731);
                                editPage.ViewModel.Undo();
                                WaitAndPump(150);
                            }
                        }
                    }
                }
            }

            // Capture Dark Theme samples (Home, Settings, About, Edit, Split, Merge, Repair)
            App.ApplyThemeIndex(2);
            ApplyOpaqueAuditBackdrop(win, isDark: true);
            foreach (string tag in new[] { "Home", "Settings", "About", "Edit", "Split", "Merge", "Repair" })
            {
                win.NavigateToTag(tag);
                LayoutWindow(win, 1222, 731);
                if (tag == "Edit")
                {
                    WaitAndPump(450);
                    LayoutWindow(win, 1222, 731);
                }
                CaptureWindow(win, Path.Combine(outDir, $"dark_{tag.ToLowerInvariant()}.png"), 1222, 731);
                if (tag == "Home")
                    CaptureHomeStatistics(win, Path.Combine(outDir, "dark_home_stats.png"), 1222, 731);
                if (tag == "Edit" && win.FindControl<ContentControl>("PageHost")?.Content is EditPage darkEditPage && darkEditPage.ViewModel.CanEditTransform)
                {
                    darkEditPage.ViewModel.RotateRight();
                    darkEditPage.ViewModel.ToggleFlipHorizontal();
                    WaitAndPump(300);
                    LayoutWindow(win, 1222, 731);
                    CaptureWindow(win, Path.Combine(outDir, "dark_edit_rotated90.png"), 1222, 731);
                    darkEditPage.ViewModel.ResetTransform();
                    WaitAndPump(200);
                }
            }

            // Capture narrow window stress (900x600) on Home, Settings, Edit, Split, Merge, Repair
            App.ApplyThemeIndex(1);
            ApplyOpaqueAuditBackdrop(win, isDark: false);
            foreach (string tag in new[] { "Home", "Settings", "Edit", "Split", "Merge", "Repair" })
            {
                win.NavigateToTag(tag);
                LayoutWindow(win, 900, 600);
                if (tag == "Edit")
                {
                    WaitAndPump(450);
                    LayoutWindow(win, 900, 600);
                }
                CaptureWindow(win, Path.Combine(outDir, $"narrow_{tag.ToLowerInvariant()}.png"), 900, 600);
                if (tag == "Home")
                    CaptureHomeStatistics(win, Path.Combine(outDir, "narrow_home_stats.png"), 900, 600);
                if (tag is "Edit" or "Split" or "Merge" or "Repair")
                {
                    var narrowFindings = AuditCurrentPage(win, $"{tag}-Narrow");
                    totalDeadButtons += narrowFindings.DeadButtons.Count;
                    totalOverlaps += narrowFindings.Overlaps.Count;
                    totalClipped += narrowFindings.Clipped.Count;
                    totalHoverBleeds += narrowFindings.HoverBleeds.Count;
                    AppendPageSection(report, $"Narrow / {tag} (900x600)", Path.Combine(outDir, $"narrow_{tag.ToLowerInvariant()}.png"), narrowFindings);
                }
            }

            // Capture the Markdown CLI Manual dialog with its themed text and surface.
            CaptureAndAuditMarkdownModal(win, repoRoot, outDir, report, ref totalHoverBleeds);

            // Multi-DPI High-Scale Verification:
            // - 125% (120 DPI) at standard 1222x731 DIPs (1528x914 px)
            // - 150% (144 DPI) at 1080p laptop work-area clamped 1200x646 DIPs (1800x969 px)
            (string Label, double Scale, double DipW, double DipH)[] dpiProfiles =
            [
                ("dpi125", 1.25, 1222, 731),
                ("dpi150", 1.50, 1200, 646),
                ("dpi175", 1.75, 1080, 620),
                ("dpi200", 2.00, 960, 600),
                ("alternate-language", 1.00, 1000, 650)
            ];

            string originalLanguage = LocalizationService.Instance.CurrentLanguage;
            foreach (var (dpiLabel, dpiScale, dipW, dipH) in dpiProfiles)
            {
                if (dpiLabel == "alternate-language")
                    LocalizationService.Instance.SetLanguage(LocalizationService.Instance.IsChineseUi ? "en-US" : "zh-Hans");
                foreach (string tag in new[] { "Home", "Edit", "Split", "Merge", "Repair", "History", "About", "Settings" })
                {
                    win.NavigateToTag(tag);
                    LayoutWindow(win, dipW, dipH);
                    if (tag == "Edit")
                    {
                        WaitAndPump(250);
                        LayoutWindow(win, dipW, dipH);
                    }

                    string dpiPng = Path.Combine(outDir, $"{dpiLabel}_{tag.ToLowerInvariant()}.png");
                    CaptureWindow(win, dpiPng, dipW, dipH, dpiScale);

                    var dpiFindings = AuditCurrentPage(win, $"{tag}-{dpiLabel}");
                    totalDeadButtons += dpiFindings.DeadButtons.Count;
                    totalOverlaps += dpiFindings.Overlaps.Count;
                    totalClipped += dpiFindings.Clipped.Count;
                    totalHoverBleeds += dpiFindings.HoverBleeds.Count;
                    AppendPageSection(report, $"{dpiLabel.ToUpperInvariant()} ({dpiScale * 100:F0}%) / {tag} ({dipW:F0}x{dipH:F0} DIPs)", dpiPng, dpiFindings);
                }
            }

            LocalizationService.Instance.SetLanguage(originalLanguage);
            // Restore standard window size before exit
            LayoutWindow(win, 1222, 731);

            report.AppendLine("---");
            report.AppendLine($"## Summary: DeadButtons={totalDeadButtons}, Overlaps={totalOverlaps}, Clipped={totalClipped}, HoverBleeds={totalHoverBleeds}, StaticViolations={totalStaticViolations}");

            string reportPath = Path.Combine(outDir, "audit-report.md");
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"[UI Audit] Complete. DeadButtons={totalDeadButtons}, Overlaps={totalOverlaps}, Clipped={totalClipped}, HoverBleeds={totalHoverBleeds}, StaticViolations={totalStaticViolations}");
            Console.WriteLine($"[UI Audit] Report: {reportPath}");
            return (totalDeadButtons + totalOverlaps + totalClipped + totalHoverBleeds + totalStaticViolations) > 0 ? 4 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[UI Audit] FAIL: {ex}");
            return 3;
        }
        finally
        {
            win.Close();
        }
    }

    private static void ApplyOpaqueAuditBackdrop(MainWindow win, bool isDark)
    {
        var bg = new SolidColorBrush(Color.Parse(isDark ? "#202020" : "#F3F5F8"));
        win.Background = bg;
        if (win.FindControl<Grid>("RootGrid") is { } rootGrid)
            rootGrid.Background = bg;
    }

    private static void PumpUi()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void WaitAndPump(int milliseconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(25);
        }
        PumpUi();
    }

    private static void LayoutWindow(Window win, double width, double height)
    {
        win.Width = width;
        win.Height = height;
        PumpUi();
        var size = new Size(width, height);
        win.Measure(size);
        win.Arrange(new Rect(size));
        win.UpdateLayout();
        PumpUi();
    }

    private static void CaptureWindow(Window win, string path, double width, double height, double dpiScale = 1.0)
    {
        // Render the root grid on the audit theme's opaque background.
        Control target = win.FindControl<Grid>("RootGrid") ?? (Control)win;
        int pxW = Math.Max(1, (int)Math.Round(width * dpiScale));
        int pxH = Math.Max(1, (int)Math.Round(height * dpiScale));
        double dpi = 96.0 * dpiScale;
        using var rtb = new RenderTargetBitmap(new PixelSize(pxW, pxH), new Vector(dpi, dpi));
        rtb.Render(target);
        using FileStream fs = File.Create(path);
#pragma warning disable CS0618
        rtb.Save(fs);
#pragma warning restore CS0618
    }

    private static List<string> AuditStaticSourceHygiene(string repoRoot)
    {
        var violations = new List<string>();
        string desktopDir = Path.Combine(repoRoot, "LivePhotoBox");
        if (!Directory.Exists(desktopDir))
            return violations;

        var fractionalFontRegex = new Regex(@"FontSize\s*=\s*""\d+\.5""", RegexOptions.Compiled);
        var handCursorRegex = new Regex(@"Cursor\s*=\s*""Hand""", RegexOptions.Compiled);

        foreach (string file in Directory.EnumerateFiles(desktopDir, "*.axaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = Path.GetRelativePath(repoRoot, file);
            // SymbolIcon uses FontSize for geometry. Text and form controls share the app scale.
            var document = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var element in document.Descendants())
            {
                if (element.Name.LocalName is "SymbolIcon" or "SymbolIconSource") continue;
                var size = element.Attribute("FontSize");
                if (element.Name.LocalName == "Setter" && element.Attribute("Property")?.Value == "FontSize")
                    size = element.Attribute("Value");
                if (size != null && double.TryParse(size.Value, System.Globalization.CultureInfo.InvariantCulture, out _))
                    violations.Add($"{rel}:{((IXmlLineInfo)size).LineNumber} uses a literal text size. Use a shared typography role.");
            }

            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                if (fractionalFontRegex.IsMatch(lines[i]))
                    violations.Add($"{rel}:{i + 1} uses fractional .5 FontSize: `{lines[i].Trim()}`");
                if (handCursorRegex.IsMatch(lines[i]))
                    violations.Add($"{rel}:{i + 1} uses web-style Cursor=\"Hand\": `{lines[i].Trim()}`");
            }
        }

        return violations;
    }

    private static void CaptureAndAuditMarkdownModal(
        MainWindow win,
        string repoRoot,
        string outDir,
        StringBuilder report,
        ref int totalHoverBleeds)
    {
        if (win.FindControl<Grid>("RootGrid") is not { } rootGrid)
            return;

        win.NavigateToTag("About");
        LayoutWindow(win, 1222, 731);

        string mdPath = Path.Combine(repoRoot, "docs", "CLI-User-Guide.zh-CN.md");
        string md = File.Exists(mdPath)
            ? File.ReadAllText(mdPath)
            : "# CLI 手册\n\n支持 `merge`、`split`、`repair` 与 `cover` 命令。\n\n```powershell\nlivephotobox split input.jpg -o out/\n```";

        var mdContainer = new Border
        {
            Width = 720,
            Height = 420,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
            Child = MarkdownRenderService.RenderToControl(md, "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/")
        };
        mdContainer.Bind(Border.BackgroundProperty, mdContainer.GetResourceObservable("LpbSurfaceSubtleBrush"));
        mdContainer.Bind(Border.BorderBrushProperty, mdContainer.GetResourceObservable("LpbBorderBrush"));

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        header.Children.Add(new TextBlock
        {
            Text = "CLI 命令行使用手册",
            Classes = { "lpb-section-title" },
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
        });
        var extBtn = new Button
        {
            Content = "使用外部程序打开",
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
        };
        extBtn.Click += (_, _) => { };
        Grid.SetColumn(extBtn, 1);
        header.Children.Add(extBtn);

        var closeBtn = new Button
        {
            Content = "知道了",
            Classes = { "lpb-btn" },
            MinWidth = 88,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };
        closeBtn.Click += (_, _) => { };

        var cardStack = new StackPanel { Spacing = 6 };
        cardStack.Children.Add(header);
        cardStack.Children.Add(mdContainer);
        cardStack.Children.Add(closeBtn);

        var dialogCard = new Border
        {
            Classes = { "lpb-card" },
            Padding = new Thickness(22, 18),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
            Child = cardStack
        };
        Controls.LpbRenderAssist.SetGrayscaleText(dialogCard, true);

        var scrim = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#66000000")),
            ZIndex = 200,
            Child = dialogCard
        };
        Grid.SetRowSpan(scrim, 2);

        rootGrid.Children.Add(scrim);
        try
        {
            LayoutWindow(win, 1222, 731);
            string modalPng = Path.Combine(outDir, "light_dialog_climanual.png");
            CaptureWindow(win, modalPng, 1222, 731);

            var modalBleeds = new List<string>();
            foreach (Button btn in scrim.GetVisualDescendants().OfType<Button>())
            {
                if (!IsEffectivelyVisible(btn) || IsInsideControlTemplate(btn)) continue;
                AuditButtonInteractiveStates(btn, modalBleeds);
            }
            totalHoverBleeds += modalBleeds.Count;
            report.AppendLine($"## Light / CLI Manual Markdown Dialog (`{Path.GetFileName(modalPng)}`)");
            report.AppendLine($"- Hover/template bleeds: **{modalBleeds.Count}**");
            report.AppendLine();
        }
        finally
        {
            rootGrid.Children.Remove(scrim);
            LayoutWindow(win, 1222, 731);
        }
    }

    private static void CaptureHomeStatistics(MainWindow win, string path, double width, double height)
    {
        if (FindPrimaryScrollViewer(win) is not { } scroll) return;
        scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        LayoutWindow(win, width, height);
        CaptureWindow(win, path, width, height);
        scroll.Offset = new Vector(0, 0);
    }

    private static ScrollViewer? FindPrimaryScrollViewer(MainWindow win)
    {
        Control? page = win.FindControl<ContentControl>("PageHost")?.Content as Control;
        if (page == null) return null;
        return page.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .OrderByDescending(sv => sv.Bounds.Width * sv.Bounds.Height)
            .FirstOrDefault();
    }

    private sealed record PageFindings(
        List<string> DeadButtons,
        List<string> Overlaps,
        List<string> Clipped,
        List<string> HoverBleeds,
        List<string> ButtonMetrics);

    private static PageFindings AuditCurrentPage(MainWindow win, string pageName)
    {
        var deadButtons = new List<string>();
        var overlaps = new List<string>();
        var clipped = new List<string>();
        var hoverBleeds = new List<string>();
        var buttonMetrics = new List<string>();

        Control? page = win.FindControl<ContentControl>("PageHost")?.Content as Control;
        if (page == null)
            return new PageFindings(deadButtons, overlaps, clipped, hoverBleeds, buttonMetrics);

        // 0. Audit hover/pressed visual-tree integrity across MainWindow shell + Page buttons
        foreach (Button btn in win.GetVisualDescendants().OfType<Button>())
        {
            if (!IsEffectivelyVisible(btn) || IsInsideControlTemplate(btn)) continue;
            AuditButtonInteractiveStates(btn, hoverBleeds);
        }

        // 1. Inspect every visible Button inside the page (excluding template internals)
        foreach (Button btn in page.GetVisualDescendants().OfType<Button>())
        {
            if (!IsEffectivelyVisible(btn)) continue;
            if (IsInsideControlTemplate(btn)) continue;

            string label = ExtractReadableLabel(btn);
            bool hasAction = HasButtonAction(btn);
            buttonMetrics.Add($"- `{label}`: `{btn.Bounds.Width:F0}×{btn.Bounds.Height:F0}` (action={hasAction})");
            if (!hasAction)
            {
                deadButtons.Add($"Button `{label}` ({btn.Bounds.Width:F0}×{btn.Bounds.Height:F0}) has no Command, Click handler, or Flyout.");
            }
            if (btn.Bounds.Width < 12 || btn.Bounds.Height < 12)
            {
                clipped.Add($"Button `{label}` collapsed to `{btn.Bounds.Width:F0}×{btn.Bounds.Height:F0}`.");
            }
        }

        // 2. Check sibling overlaps inside structured panels (StackPanel / WrapPanel / Grid with distinct cells)
        foreach (Panel panel in page.GetVisualDescendants().OfType<Panel>())
        {
            if (!IsEffectivelyVisible(panel) || IsInsideControlTemplate(panel)) continue;
            if (panel is not (Grid or StackPanel or WrapPanel)) continue;

            var visibleChildren = panel.Children
                .OfType<Control>()
                .Where(c => c.IsVisible && c.Bounds.Width > 1 && c.Bounds.Height > 1)
                .ToList();

            if (visibleChildren.Count < 2) continue;

            for (int i = 0; i < visibleChildren.Count; i++)
            {
                Control a = visibleChildren[i];
                for (int j = i + 1; j < visibleChildren.Count; j++)
                {
                    Control b = visibleChildren[j];

                    // In a Grid, intentional overlays share exact row/col & ZIndex or are background Borders
                    if (panel is Grid &&
                        Grid.GetRow(a) == Grid.GetRow(b) &&
                        Grid.GetColumn(a) == Grid.GetColumn(b) &&
                        (a is Border || b is Border || a.ZIndex != b.ZIndex))
                    {
                        continue;
                    }

                    Rect inter = a.Bounds.Intersect(b.Bounds);
                    if (inter.Width > 3 && inter.Height > 3)
                    {
                        overlaps.Add($"{panel.GetType().Name}({panel.Name ?? "?"}): `{DescribeControl(a)}` {FmtRect(a.Bounds)} overlaps `{DescribeControl(b)}` {FmtRect(b.Bounds)} by {inter.Width:F0}×{inter.Height:F0}");
                    }
                }
            }
        }

        // 3. Check clipping / overflow of visible interactive controls against their direct parent
        foreach (Control ctrl in page.GetVisualDescendants().OfType<Control>())
        {
            if (!IsEffectivelyVisible(ctrl) || IsInsideControlTemplate(ctrl)) continue;
            if (ctrl is not (Button or TextBox or ComboBox or ToggleSwitch or RadioButton)) continue;
            if (ctrl.GetVisualParent() is not Control parent) continue;
            if (parent is ScrollContentPresenter or ScrollViewer) continue;
            if (parent.Bounds.Width <= 0 || parent.Bounds.Height <= 0) continue;

            if (ctrl.Bounds.Right > parent.Bounds.Width + 2 || ctrl.Bounds.Bottom > parent.Bounds.Height + 2)
            {
                clipped.Add($"`{DescribeControl(ctrl)}` ({FmtRect(ctrl.Bounds)}) overflows parent `{DescribeControl(parent)}` ({parent.Bounds.Width:F0}×{parent.Bounds.Height:F0})");
            }
        }

        foreach (var timecode in page.GetVisualDescendants().OfType<TextBlock>())
        {
            if (timecode.Name is not ("StageCurrentTimecode" or "StageTotalTimecode") ||
                !IsEffectivelyVisible(timecode) || string.IsNullOrEmpty(timecode.Text))
                continue;

            double textWidth = timecode.TextLayout.Width;
            if (textWidth > timecode.Bounds.Width + 0.5)
                clipped.Add($"Timecode `{timecode.Text}` requires {textWidth:F1} DIPs but has {timecode.Bounds.Width:F1}.");
        }

        return new PageFindings(deadButtons, overlaps, clipped, hoverBleeds, buttonMetrics);
    }

    private static void AuditButtonInteractiveStates(Button btn, List<string> hoverBleeds)
    {
        string label = ExtractReadableLabel(btn);
        var pc = (IPseudoClasses)btn.Classes;

        foreach (string state in new[] { "rest", ":pointerover", ":pressed" })
        {
            if (state == ":pointerover") pc.Set(":pointerover", true);
            else if (state == ":pressed") { pc.Set(":pointerover", true); pc.Set(":pressed", true); }
            PumpUi();

            try
            {
                var templateBorders = btn.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => ReferenceEquals(b.TemplatedParent, btn))
                    .ToList();

                var templatePresenters = btn.GetVisualDescendants()
                    .OfType<ContentPresenter>()
                    .Where(cp => ReferenceEquals(cp.TemplatedParent, btn))
                    .ToList();

                // Rule A: When an outer template Border exists, inner ContentPresenter must NEVER paint its own background box
                if (templateBorders.Count > 0)
                {
                    foreach (ContentPresenter cp in templatePresenters)
                    {
                        if (HasVisibleBrush(cp.Background))
                        {
                            hoverBleeds.Add($"[{state}] Inner ContentPresenter#{cp.Name} inside `{label}` painted non-transparent Background `{FmtBrush(cp.Background)}` behind text!");
                        }
                    }
                }

                // Rule B: Pure text/link/cell buttons (lpb-btn-text / lpb-cell-btn / lpb-toggle-link) must NEVER paint ANY hover/pressed background box
                if (btn.Classes.Contains("lpb-btn-text") || btn.Classes.Contains("lpb-cell-btn") || btn.Classes.Contains("lpb-toggle-link"))
                {
                    if (HasVisibleBrush(btn.Background))
                        hoverBleeds.Add($"[{state}] Pure text/cell button `{label}` has non-transparent Background `{FmtBrush(btn.Background)}`.");

                    foreach (Border b in templateBorders)
                    {
                        if (HasVisibleBrush(b.Background))
                            hoverBleeds.Add($"[{state}] Pure text/cell button `{label}` surface Border#{b.Name} painted Background `{FmtBrush(b.Background)}`.");
                    }
                }
            }
            finally
            {
                pc.Set(":pointerover", false);
                pc.Set(":pressed", false);
            }
        }
        PumpUi();
    }

    private static void CaptureHoverProofSheet(MainWindow win, SplitPage splitPage, string outPath)
    {
        var targets = new List<Button>();
        if (splitPage.FindControl<Button>("StartSplitButton") is { } startBtn) targets.Add(startBtn);
        if (splitPage.FindControl<Button>("AddFilesButton") is { } addBtn) targets.Add(addBtn);
        if (splitPage.FindControl<Button>("ScanButton") is { } scanBtn) targets.Add(scanBtn);
        Button? firstCellBtn = splitPage.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("lpb-cell-btn") && IsEffectivelyVisible(b));
        if (firstCellBtn != null) targets.Add(firstCellBtn);

        try
        {
            foreach (Button b in targets)
                ((IPseudoClasses)b.Classes).Set(":pointerover", true);
            LayoutWindow(win, 1222, 731);
            CaptureWindow(win, outPath, 1222, 731);
        }
        finally
        {
            foreach (Button b in targets)
                ((IPseudoClasses)b.Classes).Set(":pointerover", false);
            PumpUi();
        }
    }

    private static bool HasVisibleBrush(IBrush? brush)
    {
        if (brush == null) return false;
        if (brush.Opacity <= 0.001) return false;
        if (brush is ISolidColorBrush sb) return sb.Color.A > 0;
        return true;
    }

    private static string FmtBrush(IBrush? brush)
    {
        if (brush is ISolidColorBrush sb) return sb.Color.ToString();
        return brush?.GetType().Name ?? "null";
    }

    private static bool IsEffectivelyVisible(Visual visual)
    {
        Visual? cur = visual;
        while (cur != null)
        {
            if (!cur.IsVisible) return false;
            cur = cur.GetVisualParent();
        }
        return true;
    }

    private static bool IsInsideControlTemplate(Control ctrl) => ctrl.TemplatedParent != null;

    private static bool HasButtonAction(Button btn)
    {
        if (btn.Command != null || btn.Flyout != null)
            return true;

        if (btn is ToggleButton or RadioButton or CheckBox)
            return true;

        // Inspect Interactive._eventHandlers via reflection to detect ClickEvent / PointerPressedEvent subscriptions
        try
        {
            FieldInfo? field = typeof(Interactive).GetField("_eventHandlers", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field?.GetValue(btn) is System.Collections.IDictionary dict)
            {
                if (dict.Contains(Button.ClickEvent) || dict.Contains(InputElement.PointerPressedEvent))
                    return true;
            }
        }
        catch
        {
            // Fallback: assume wired if reflection unavailable
            return true;
        }

        return false;
    }

    private static string ExtractReadableLabel(Button btn)
    {
        if (!string.IsNullOrWhiteSpace(btn.Name))
            return $"{btn.Name} ({ExtractText(btn)})";
        return ExtractText(btn);
    }

    private static string ExtractText(Control ctrl)
    {
        if (ctrl is ContentControl cc && cc.Content is string s && !string.IsNullOrWhiteSpace(s))
            return s.Trim();

        var texts = ctrl.GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(t => t.Text?.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        if (texts.Count > 0)
            return string.Join(" ", texts);

        object? tip = ToolTip.GetTip(ctrl);
        if (tip is string tipStr && !string.IsNullOrWhiteSpace(tipStr))
            return $"[tip:{tipStr}]";

        return ctrl.GetType().Name;
    }

    private static string DescribeControl(Control c)
    {
        string name = string.IsNullOrWhiteSpace(c.Name) ? c.GetType().Name : $"{c.GetType().Name}#{c.Name}";
        if (c is Button b) return $"{name}('{ExtractText(b)}')";
        if (c is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) return $"{name}('{tb.Text.Trim()[..Math.Min(18, tb.Text.Trim().Length)]}')";
        return name;
    }

    private static string FmtRect(Rect r) => $"[{r.X:F0},{r.Y:F0} {r.Width:F0}×{r.Height:F0}]";

    private static void AppendPageSection(StringBuilder sb, string title, string pngPath, PageFindings f)
    {
        sb.AppendLine($"## {title}");
        sb.AppendLine($"- Screenshot: `{Path.GetFileName(pngPath)}`");
        sb.AppendLine($"- Dead buttons: `{f.DeadButtons.Count}` | Overlaps: `{f.Overlaps.Count}` | Clipped: `{f.Clipped.Count}` | HoverBleeds: `{f.HoverBleeds.Count}`");
        if (f.HoverBleeds.Count > 0)
        {
            sb.AppendLine("### Hover / Template Bleeds");
            foreach (string h in f.HoverBleeds.Take(20)) sb.AppendLine($"- {h}");
        }
        if (f.DeadButtons.Count > 0)
        {
            sb.AppendLine("### Dead Buttons");
            foreach (string d in f.DeadButtons) sb.AppendLine($"- {d}");
        }
        if (f.Overlaps.Count > 0)
        {
            sb.AppendLine("### Overlaps");
            foreach (string o in f.Overlaps.Take(20)) sb.AppendLine($"- {o}");
        }
        if (f.Clipped.Count > 0)
        {
            sb.AppendLine("### Clipped / Overflow");
            foreach (string c in f.Clipped.Take(20)) sb.AppendLine($"- {c}");
        }
        if (f.ButtonMetrics.Count > 0)
        {
            sb.AppendLine("### Button Metrics");
            foreach (string m in f.ButtonMetrics) sb.AppendLine(m);
        }
        sb.AppendLine();
    }
}
