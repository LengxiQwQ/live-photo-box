using LivePhotoBox.Cli.Infrastructure;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Interop;
using System;
using System.CommandLine;
using System.Linq;
using System.Text.Json;

namespace LivePhotoBox.Cli.Commands
{
    internal static class ProtocolsCommand
    {
        // Devices supported per merge protocol, aligned with ProtocolFormatMatrix.Matrix index.
        // CLI-only display data (the GUI picks protocols via a combo box and does not need this table).
        private static readonly string[] MergeDevices =
        [
            "Windows / Android (universal)",          // 0 fusion
            "Windows / Xiaomi (legacy MIUI) / Pixel", // 1 micro video
            "Windows / Xiaomi / Pixel",               // 2 motion photo
            "Windows / Xiaomi / OPPO",                // 3 oppo
            "Windows / vivo (≥ x300)",                // 4 vivo
            "Windows / Samsung",                      // 5 samsung
            "HUAWEI / Honor",                         // 6 huawei
            "Apple",
            "vivo (legacy dual file)",
        ];

        // true = supported, false = in testing
        private static readonly bool[] MergeSupported =
            [false, false, false, false, false, false, false, false, false];

        // Split protocol catalog: protocol-free neutral split plus Apple and legacy vivo dual-file split.
        private static readonly (string Name, string Devices, bool Supported)[] SplitProtocols =
        [
            ("None (split only)",  "Protocol-free media", true),
            ("Apple", "Apple", false),
            ("vivo (legacy)", "vivo", false),
        ];

        public static Command Create()
        {
            var jsonOpt = new Option<bool>("--json") { Description = "Output in JSON format" };

            var cmd = new Command("protocols", "List supported protocols and format combinations")
            {
                jsonOpt
            };

            cmd.SetAction(parseResult =>
            {
                var json = parseResult.GetValue(jsonOpt);
                if (json)
                    PrintJson();
                else
                    PrintTable();
            });

            return cmd;
        }

        private static void PrintTable()
        {
            PrintBackendNotice();
            Console.WriteLine();
            CliConsole.WriteLine("Merge — protocol × format compatibility", CliConsole.Accent);
            Console.WriteLine();

            // 格式列使用带空格的可读名（如 JPEG + MP4），列宽 = 名称长度 + 2 空格间隔
            string[] fmt = ProtocolFormatMatrix.FormatNames;
            int[] colW = fmt.Select(f => f.Length + 2).ToArray();

            Console.Write($"{"Protocol".PadRight(24)} ");
            for (int f = 0; f < fmt.Length; f++)
                Console.Write(fmt[f].PadRight(colW[f]));
            Console.WriteLine();

            Console.Write($"{new string('─', 24)} ");
            for (int f = 0; f < fmt.Length; f++)
                Console.Write(new string('─', colW[f] - 2) + "  ");
            Console.WriteLine();

            for (int p = 1; p < ProtocolFormatMatrix.Matrix.Length; p++)
            {
                string display = ProtocolNameResolver.ProtocolDisplayNames[p];
                Console.Write(display.PadRight(24));
                Console.Write(" ");
                for (int f = 0; f < fmt.Length; f++)
                {
                    WriteMark(ProtocolFormatMatrix.Matrix[p][f]);
                    Console.Write(new string(' ', Math.Max(1, colW[f] - 4))); // "  ✅" 占 2 空格 + 2 单元格宽度 = 4 列
                }
                Console.WriteLine();
            }

            Console.WriteLine();
            WriteLegend();
            Console.WriteLine();
            WriteIndexLine("Protocol indices: ", "micro video=1  motion photo=2  oppo=3  vivo=4  samsung=5  huawei=6  apple=7  vivo-legacy=8");
            WriteIndexLine("Format indices:   ", "jpg+mp4=0  jpg+mov=1  heic+mp4=2  heic+mov=3  heic+mp4-h265=4");
            Console.WriteLine();

            PrintDeviceTable("Merge — devices & availability",
                ProtocolNameResolver.ProtocolDisplayNames.Skip(1).ToArray(),
                MergeDevices.Skip(1).ToArray(),
                MergeSupported.Skip(1).ToArray());
            PrintDeviceTable("Split — devices & availability",
                SplitProtocols.Select(p => p.Name).ToArray(),
                SplitProtocols.Select(p => p.Devices).ToArray(),
                SplitProtocols.Select(p => p.Supported).ToArray());

            PrintSplitFormatMatrix();
            WriteIndexLine("Split protocol indices: ", "none=0  apple=1  vivo=2");
            WriteIndexLine("Split format indices:   ", "keep=0  jpg+mov=1  heic+mov=2  jpg+mp4=3");

            // Repair — fixes metadata; no protocol choice involved.
            Console.WriteLine();
            CliConsole.WriteLine("Repair — metadata fixes (no protocol needed)", CliConsole.Accent);
            Console.WriteLine();
            Console.WriteLine("Fixes rotation, embedded thumbnails, HEIC orientation, and video rotation.");
            Console.WriteLine("Repairs Apple Live Photos and Samsung Motion Photos by default (use --all-devices for other devices).");
        }

        // Prints a "protocol × devices × availability" table (merge or split).
        private static void PrintDeviceTable(string title, string[] names, string[] devices, bool[] supported)
        {
            int nameW = Math.Max("Protocol".Length, names.Max(n => n.Length));
            int devW = Math.Max("Devices".Length, devices.Max(d => d.Length));

            Console.WriteLine();
            CliConsole.WriteLine($"{title}", CliConsole.Accent);
            Console.WriteLine();
            Console.Write("Protocol".PadRight(nameW));
            Console.Write("   ");
            Console.Write("Devices".PadRight(devW));
            Console.Write("   Status");
            Console.WriteLine();
            Console.WriteLine($"{new string('─', nameW)}   {new string('─', devW)}   ──────────");

            for (int i = 0; i < names.Length; i++)
            {
                Console.Write(names[i].PadRight(nameW));
                Console.Write("   ");
                Console.Write(devices[i].PadRight(devW));
                Console.Write("   ");
                WriteAvailability(supported[i]);
                Console.WriteLine();
            }
        }

        // Prints the split "protocol × format" compatibility matrix (none/apple/vivo × keep/jpg+mov/heic+mov/jpg+mp4).
        private static void PrintSplitFormatMatrix()
        {
            Console.WriteLine();
            CliConsole.WriteLine("Split — protocol × format compatibility", CliConsole.Accent);
            Console.WriteLine();

            // split 格式列也统一为带空格的可读名（jpg+mov → JPG + MOV）
            string[] fmtNames = SplitCommand.SplitFormatNames
                .Select(f => f == "keep" ? "keep" : f.ToUpperInvariant().Replace("+", " + "))
                .ToArray();
            int protocolCount = SplitProtocols.Length;
            int nameW = Math.Max("Protocol".Length, SplitProtocols.Max(p => p.Name.Length));
            int fmtW = Math.Max(8, fmtNames.Max(f => f.Length) + 1);

            Console.Write("Protocol".PadRight(nameW));
            Console.Write(" ");
            for (int f = 0; f < fmtNames.Length; f++)
            {
                Console.Write(fmtNames[f].PadRight(fmtW));
                Console.Write("   ");
            }
            Console.WriteLine();

            Console.Write(new string('─', nameW));
            Console.Write(" ");
            for (int f = 0; f < fmtNames.Length; f++)
            {
                Console.Write(new string('─', fmtW));
                Console.Write("   ");
            }
            Console.WriteLine();

            for (int s = 0; s < protocolCount; s++)
            {
                Console.Write(SplitProtocols[s].Name.PadRight(nameW));
                Console.Write(" ");
                for (int f = 0; f < fmtNames.Length; f++)
                {
                    WriteMark(SplitCommand.SplitFormatMatrix[s][f]);
                    Console.Write(new string(' ', Math.Max(1, fmtW - 4)));
                    Console.Write("   ");
                }
                Console.WriteLine();
            }
        }

        private static void WriteAvailability(bool supported)
        {
            if (CliConsole.UseColor)
            {
                if (supported)
                {
                    CliConsole.Write("✅", CliConsole.Success);
                    Console.Write(" Supported");
                }
                else
                {
                    CliConsole.Write("🟡", CliConsole.Notice);
                    Console.Write(" Device acceptance pending");
                }
            }
            else
            {
                Console.Write(supported ? "✅ Supported" : "🟡 Device acceptance pending");
            }
        }

        // "fusion=0  micro video=1 ..." — name plain white, "=index" in yellow.
        private static void WriteIndexLine(string prefix, string rest)
        {
            Console.Write(prefix);
            if (!CliConsole.UseColor)
            {
                Console.WriteLine(rest);
                return;
            }

            // 条目以两个空格分隔；条目内部的名字可含单个空格（如 "micro video=1"）。
            foreach (var entry in rest.Split(new[] { "  " }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = entry.IndexOf('=');
                if (eq > 0)
                {
                    Console.Write(entry.Substring(0, eq));
                    CliConsole.Write(entry.Substring(eq), CliConsole.Highlight);
                }
                else
                {
                    Console.Write(entry);
                }
                Console.Write("  ");
            }
            Console.WriteLine();
        }

        private static void WriteMark(bool available)
        {
            if (CliConsole.UseColor)
            {
                CliConsole.Write($"  {(available ? "✅" : "✖️")}",
                    available ? CliConsole.Success : CliConsole.Error);
            }
            else
            {
                Console.Write(available ? "  ✅" : "  ✖️");
            }
        }

        private static void WriteLegend()
        {
            if (CliConsole.UseColor)
            {
                CliConsole.Write("✅", CliConsole.Success);
                Console.Write(" = supported   ");
                CliConsole.Write("✖️", CliConsole.Error);
                Console.WriteLine(" = not supported");
            }
            else
            {
                Console.WriteLine("✅ = supported   ✖️ = not supported");
            }
        }

        private static void PrintJson()
        {
            var runtime = NativeRuntime.Probe();
            var protocols = new object[ProtocolFormatMatrix.Matrix.Length - 1];
            for (int p = 1; p < ProtocolFormatMatrix.Matrix.Length; p++)
            {
                int fmtCount = ProtocolFormatMatrix.FormatNames.Length;
                var formats = new string[fmtCount];
                for (int f = 0; f < fmtCount; f++)
                    formats[f] = ProtocolFormatMatrix.Matrix[p][f] ? ProtocolFormatMatrix.FormatNames[f] : null!;

                protocols[p - 1] = new
                {
                    index = p,
                    name = ProtocolNameResolver.ProtocolNames[p],
                    displayName = ProtocolNameResolver.ProtocolDisplayNames[p],
                    devices = MergeDevices[p],
                    status = MergeSupported[p] ? "Supported" : "Device acceptance pending",
                    writerAvailable = true,
                    defaultFormat = ProtocolFormatMatrix.FormatNames[ProtocolFormatMatrix.GetDefaultFormat(p)],
                    versions = ProtocolNameResolver.GetTargetVersions(p),
                    defaultVersion = ProtocolNameResolver.GetDefaultTargetVersion(p),
                    formats = Array.FindAll(formats, f => f != null)
                };
            }

            int splitProtocolCount = SplitProtocols.Length;
            var split = new object[splitProtocolCount];
            for (int s = 0; s < splitProtocolCount; s++)
            {
                int fmtCount = SplitCommand.SplitFormatNames.Length;
                var formats = new string[fmtCount];
                for (int f = 0; f < fmtCount; f++)
                    formats[f] = SplitCommand.SplitFormatMatrix[s][f] ? SplitCommand.SplitFormatNames[f] : null!;

                split[s] = new
                {
                    index = s,
                    name = SplitProtocols[s].Name,
                    devices = SplitProtocols[s].Devices,
                    status = SplitProtocols[s].Supported ? "Supported" : "Device acceptance pending",
                    writerAvailable = true,
                    defaultFormat = SplitCommand.SplitFormatNames[ProtocolFormatMatrix.GetDefaultSplitFormat(s)],
                    formats = Array.FindAll(formats, f => f != null)
                };
            }

            var json = JsonSerializer.Serialize(new
            {
                backendMode = "rebuilt",
                protocolCommands = "rebuilt",
                notice = "Implemented target catalog; each source request still requires Native validation. Device acceptance is not implied.",
                runtime = new { available = runtime.IsAvailable, diagnostic = runtime.Diagnostic },
                protocols,
                split
            }, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(json);
        }

        private static void PrintBackendNotice()
        {
            CliConsole.WriteLine("Engine: Rebuilt (Native)", CliConsole.Accent);
            var runtime = NativeRuntime.Probe();
            if (!runtime.IsAvailable)
                CliConsole.WriteLine("Native runtime unavailable: " + runtime.Diagnostic, CliConsole.Error);
            CliConsole.WriteLine(
                "Implemented target catalog; validate the actual source request. Split exports protocol-free media or Apple/legacy vivo pairs. Device acceptance is not implied.",
                CliConsole.Notice);
        }
    }
}
