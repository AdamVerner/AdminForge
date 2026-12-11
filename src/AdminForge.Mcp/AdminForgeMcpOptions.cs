namespace AdminForge;

public sealed class AdminForgeMcpOptions
{
    /// <summary>Where the server is mounted.</summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>
    /// The authorization policy every MCP request must pass; null uses the panel's own. An MCP client
    /// sends a bearer token, so the policy needs a scheme that reads one.
    /// </summary>
    public string? Policy { get; set; }
}
