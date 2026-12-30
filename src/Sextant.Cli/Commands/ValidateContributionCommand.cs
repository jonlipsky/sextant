using System.CommandLine;
using System.Text.Json;
using Sextant.Service.Contributions;

namespace Sextant.Cli.Commands;

internal static class ValidateContributionCommand
{
    public static Command Build()
    {
        var file = new Argument<string>("artifact");
        var limit = new Option<long>("--max-bytes")
        {
            DefaultValueFactory = _ => ContributionPolicy.Default.MaxArtifactBytes
        };
        var command = new Command("validate-contribution", "Check a trusted local contribution and print JSON coverage without importing") { file, limit };
        command.SetAction(async (args, ct) =>
        {
            try
            {
                await using var stream = File.OpenRead(args.GetValue(file)!);
                var report = await ContributionReport.InspectAsync(stream, args.GetValue(limit), ct);
                Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"Contribution validation failed ({ex.GetType().Name}).");
                return 1;
            }
        });
        return command;
    }
}
