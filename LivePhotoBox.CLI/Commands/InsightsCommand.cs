using System;
using System.CommandLine;
using System.Linq;
using LivePhotoBox.Services;

namespace LivePhotoBox.Cli.Commands;

internal static class InsightsCommand
{
    internal static Command Create()
    {
        var command = new Command("insights", "View local statistics and manage optional detailed reporting.");
        var status = new Command("status", "Show local task totals and reporting status.");
        status.SetAction(_ =>
        {
            var settings = InsightsUpload.ReadPreferences();
            var days = LocalInsights.GetSummary(30).Days;
            Console.WriteLine($"Last 30 days on this computer: {days.Sum(day => day.Tasks)} tasks, " +
                $"{days.Sum(day => day.Exported)} items, {days.Sum(day => day.Failed)} failed items.");
            Console.WriteLine($"Detailed usage & error reporting: {State(settings.DetailedEnabled)}.");
            if (!InsightsUpload.CanUpload)
                Console.WriteLine("Online reporting is disabled for this run.");
        });
        var sync = new Command("sync", "Try to send queued reports now.");
        sync.SetAction(async (_, token) =>
        {
            if (!InsightsUpload.CanUpload)
            {
                Console.WriteLine("No reports sent: online reporting is disabled for this run.");
                return 0;
            }

            if (await InsightsUpload.SyncAsync(token)) return 0;
            Console.WriteLine("Some reports are still pending.");
            return 1;
        });
        command.Subcommands.Add(status);
        command.Subcommands.Add(CreateToggle("enable", true));
        command.Subcommands.Add(CreateToggle("disable", false));
        command.Subcommands.Add(sync);
        return command;
    }

    private static Command CreateToggle(string name, bool enabled)
    {
        var category = new Argument<string?>("category")
        {
            Description = "Optional legacy category name (all map to detailed usage & error reporting).",
            Arity = ArgumentArity.ZeroOrOne
        };
        var command = new Command(name, $"Turn {State(enabled)} detailed usage and error reporting.") { category };
        command.SetAction(_ =>
        {
            InsightsUpload.SetDetailedEnabled(enabled);
            bool actual = InsightsUpload.IsDetailedEnabled;
            Console.WriteLine($"Detailed usage & error reporting: {State(actual)}.");
            return actual == enabled ? 0 : 1;
        });
        return command;
    }

    private static string State(bool enabled) => enabled ? "on" : "off";
}
