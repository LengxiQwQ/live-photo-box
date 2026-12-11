using System;
using System.CommandLine;
using System.Linq;
using LivePhotoBox.Services;

namespace LivePhotoBox.Cli.Commands;

internal static class InsightsCommand
{
    internal static Command Create()
    {
        var command = new Command("insights", "View local statistics and manage optional reporting.");
        var status = new Command("status", "Show local task totals and reporting settings.");
        status.SetAction(_ =>
        {
            var settings = InsightsUpload.ReadPreferences();
            var days = LocalInsights.GetSummary(30).Days;
            Console.WriteLine($"Last 30 days on this computer: {days.Sum(day => day.Tasks)} tasks, " +
                $"{days.Sum(day => day.Exported)} live photos, {days.Sum(day => day.Failed)} failed items.");
            Console.WriteLine($"Usage: {State(settings.Usage)}; diagnostics: {State(settings.Diagnostics)}; " +
                $"region: {State(settings.Region)}; camera: {State(settings.Camera)}.");
        });
        var sync = new Command("sync", "Try to send queued reports now.");
        sync.SetAction(async (_, token) =>
        {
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
        var category = new Argument<string>("category");
        category.AcceptOnlyFromAmong("usage", "diagnostics", "region", "camera");
        var command = new Command(name, $"Turn {State(enabled)} reporting for a category.") { category };
        command.SetAction(result =>
        {
            string selected = result.GetValue(category)!;
            InsightsUpload.ChangePreferences(options => selected switch
            {
                "usage" => options with { Usage = enabled },
                "diagnostics" => options with { Diagnostics = enabled },
                "region" => options with { Region = enabled },
                "camera" => options with { Camera = enabled },
                _ => options
            });
            var saved = InsightsUpload.ReadPreferences();
            bool actual = selected switch
            {
                "usage" => saved.Usage,
                "diagnostics" => saved.Diagnostics,
                "region" => saved.Region,
                _ => saved.Camera
            };
            Console.WriteLine($"{selected}: {State(actual)}.");
            return actual == enabled ? 0 : 1;
        });
        return command;
    }

    private static string State(bool enabled) => enabled ? "on" : "off";
}
