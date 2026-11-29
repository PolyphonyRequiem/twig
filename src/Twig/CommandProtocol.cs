using System.Text.Json.Serialization;

namespace Twig;

internal sealed record CommandInvocation(int Version, string[] Arguments, string Directory, string MetadataHome,
    bool OutputRedirected);

[JsonSerializable(typeof(CommandInvocation))]
internal sealed partial class CommandWireJson : JsonSerializerContext;
