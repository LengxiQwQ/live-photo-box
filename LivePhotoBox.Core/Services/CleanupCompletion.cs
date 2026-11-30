using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.Services;

internal static class CleanupCompletion
{
    internal static Task<ProductOperationOutcome> ApplyAsync(ProductOperationOutcome outcome,
        IReadOnlyList<string> failures, string outputDirectory, CancellationToken token)
    {
        if (failures.Count == 0) return Task.FromResult(outcome);
        var warnings = outcome.Warnings.Concat(failures).Distinct(StringComparer.Ordinal).ToList();

        // P2-04: Do not move committed outputs to quarantine or downgrade status to Warning.
        // The core operation succeeded; staging cleanup failures are purely secondary environment notices.
        var paths = outcome.CommittedOutputs.Count == 0 ? "本次未生成输出。" : "实际输出：" + Environment.NewLine +
            string.Join(Environment.NewLine, outcome.CommittedOutputs.Select(output => output.Role + ": " + output.Path));
        string message = string.Join(Environment.NewLine, new[] { outcome.Details }.Where(text => !string.IsNullOrWhiteSpace(text))) +
            Environment.NewLine + string.Join(Environment.NewLine, failures.Select(f => "临时文件未能完全清理：" + f)) +
            Environment.NewLine + paths;

        return Task.FromResult(outcome with
        {
            Warnings = warnings,
            Diagnostic = outcome.Diagnostic with { Message = message }
        });
    }
}
