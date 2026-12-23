namespace AiOps.Mcp;

/// <summary>The command line: <c>--http</c> selects the transport, everything else is configuration.</summary>
/// <param name="Http">Streamable HTTP instead of stdio.</param>
/// <param name="Configuration">
/// The arguments without <c>--http</c>. The configuration parser takes a switch without a value for a
/// key and the next argument for its value, so "--http --Urls=http://127.0.0.1:5100" would lose the
/// address and listen on every one.
/// </param>
internal sealed record HostArguments(bool Http, string[] Configuration)
{
    private const string HttpSwitch = "--http";

    public static HostArguments Parse(string[] args)
        => new(args.Contains(HttpSwitch), args.Where(a => a != HttpSwitch).ToArray());
}
