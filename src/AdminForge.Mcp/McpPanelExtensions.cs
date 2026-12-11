using AdminForge.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AdminForge;

public static class McpPanelExtensions
{
    /// <summary>
    /// Serves the panel as MCP tools. Every call runs as the request's user through the same
    /// pipeline as the panel; the host authenticates the request. <c>MapAdminForge()</c> maps it.
    /// </summary>
    public static PanelBuilder UseMcp(
        this PanelBuilder panel,
        Action<AdminForgeMcpOptions>? configure = null
    )
    {
        var options = new AdminForgeMcpOptions();
        configure?.Invoke(options);
        var services = panel.Services;
        services.AddSingleton(sp =>
            PanelTools.Build(
                sp.GetRequiredService<PanelModel>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("AdminForge.Mcp")
            )
        );
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true);
        // The host's MCP server is shared: the panel configures it only for requests on its own path.
        services.Configure<HttpServerTransportOptions>(transport =>
        {
            var next = transport.ConfigureSessionOptions;
            transport.ConfigureSessionOptions = async (http, mcp, ct) =>
            {
                if (http.Request.Path.StartsWithSegments(options.Path))
                    ConfigurePanelServer(http.RequestServices, mcp);
                else if (next is not null)
                    await next(http, mcp, ct).ConfigureAwait(false);
            };
        });

        panel.Endpoints.Add(
            (endpoints, model) =>
            {
                var policy =
                    options.Policy
                    ?? model.Policy
                    ?? throw new InvalidOperationException(
                        "AdminForge MCP needs a policy: set UseMcp(o => o.Policy = ...) or call RequireAuthorization(...) on the panel."
                    );
                // Builds the catalogue now, so a tool name clash fails startup instead of a call.
                endpoints.ServiceProvider.GetRequiredService<PanelTools>();
                endpoints.MapMcp(options.Path).RequireAuthorization(policy);
            }
        );
        return panel;
    }

    private static void ConfigurePanelServer(IServiceProvider services, McpServerOptions mcp)
    {
        var model = services.GetRequiredService<PanelModel>();
        var tools = services.GetRequiredService<PanelTools>();
        mcp.ToolCollection ??= [];
        foreach (var tool in tools.All)
            mcp.ToolCollection.Add(tool);
        mcp.ServerInfo = new Implementation
        {
            Name = model.Title,
            Version = typeof(McpPanelExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        };
        var env = model.Environment is { } e ? $" ({e.Label})" : "";
        mcp.ServerInstructions =
            $"{model.Title}{env}: the admin panel as tools. list_* returns the list columns of a page; "
            + "get_* returns every column of one row and the first rows of its related tables. "
            + "Keys are the strings list_* shows. Tools you do not see are ones you may not run.";
        mcp.Filters.Request.ListToolsFilters.Add(next =>
            async (ctx, ct) =>
            {
                var result = await next(ctx, ct).ConfigureAwait(false);
                var adminPanel = PanelTool.Panel(ctx.Services!);
                var byName = ctx.Services!.GetRequiredService<PanelTools>().ByName;
                var visible = new List<Tool>();
                foreach (var tool in result.Tools)
                {
                    if (!byName.TryGetValue(tool.Name, out var panelTool))
                    {
                        visible.Add(tool);
                        continue;
                    }
                    if (!await panelTool.IsAllowedAsync(adminPanel, ct).ConfigureAwait(false))
                        continue;
                    // A choice loader that fails, already logged, lists its tool without choices.
                    try
                    {
                        visible.Add(
                            await panelTool.DescribeAsync(adminPanel, ct).ConfigureAwait(false)
                        );
                    }
                    catch (AdminRejection)
                    {
                        visible.Add(tool);
                    }
                }
                result.Tools = visible;
                return result;
            }
        );
    }
}
