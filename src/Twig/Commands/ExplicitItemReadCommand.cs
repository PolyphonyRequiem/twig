using System.ComponentModel;
using System.Security;
using System.Text.Json;
using Twig.Formatters;
using Twig.Rendering;

namespace Twig.Commands;

internal static class ExplicitItemReadCommand
{
    private const string Usage = "Usage: twig show <native-id> --connection <uuid> [-o <format>]";

    internal static async Task<int> ExecuteAsync(string[] args)
    {
        var format = OutputFormats.Normalize(StructuredMutationArgumentValidator.GetOutputFormat(args)) ?? OutputFormats.Default;
        var connection = Guid.Empty;
        string? id = null;
        var outputSpecified = false;
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--connection" when connection == Guid.Empty && ++index < args.Length
                    && Guid.TryParseExact(args[index], "D", out connection) && connection != Guid.Empty:
                    break;
                case "--id" when id is null && ++index < args.Length && !args[index].StartsWith('-'):
                    id = args[index];
                    break;
                case "-o" or "--output" when !outputSpecified && ++index < args.Length
                    && OutputFormats.Normalize(args[index]) is { } requested:
                    format = requested;
                    outputSpecified = true;
                    break;
                case var positional when id is null && !positional.StartsWith('-'):
                    id = positional;
                    break;
                default: return Error(Usage, 2);
            }
        }
        if (connection == Guid.Empty || !ItemReadWire.ValidId(id)) return Error(Usage, 2);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var reply = await ServerCommandClient.ReadItemAsync(new(ItemReadWire.Version, connection, id), timeout.Token);
            if (reply.Item is not { } item)
                return Error(reply.Outcome switch
                {
                    "invalid-request" => "The server refused the item read request.",
                    "unsupported-version" => "The server does not support this item read version.",
                    "denied" => "The connection is not authorized for this item read.",
                    "not-found" => "The requested item was not found on the authorized connection.",
                    "unavailable" => "The requested item could not be read.",
                    _ => throw new InvalidDataException("Unexpected item read outcome."),
                }, 1);
            switch (format)
            {
                case "json" or "json-full" or "json-compact":
                    Console.WriteLine(JsonSerializer.Serialize(item, ItemReadJson.Default.ItemReadItem));
                    break;
                case "minimal" or "ids":
                    Console.WriteLine(item.Id);
                    break;
                case "human":
                    var title = item.Fields.GetValueOrDefault(TitleField(item.Provider)) is { Kind: "text" } field
                        ? field.Value.GetString() : null;
                    Console.WriteLine($"{item.Id}  {SingleLine(item.Type)}{(title is null ? "" : $"  {SingleLine(title)}")}");
                    break;
                default: throw new InvalidDataException("Unexpected output format.");
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
            or TimeoutException or JsonException or KeyNotFoundException or ArgumentException or NotSupportedException
            or Win32Exception or SecurityException or OperationCanceledException)
        {
            return Error("The selected Twig owner did not return an item. " + error.Message, 1);
        }

        int Error(string message, int exitCode)
        {
            CommandError.Write(new RendererFactory(), Console.Error, format, message);
            return exitCode;
        }
    }

    private static string TitleField(string provider) => provider switch
    {
        "ado" => "System.Title",
        "github" => Providers.GitHub.GitHubProvider.Title,
        "twig" => Providers.Native.NativeProvider.Title,
        _ => "",
    };

    private static string SingleLine(string text) => new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}
