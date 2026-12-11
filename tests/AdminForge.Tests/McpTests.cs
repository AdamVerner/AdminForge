using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static AdminForge.Tests.PanelHost;

namespace AdminForge.Tests;

public sealed record AssignInput(int AssigneeId, string Reason);

public sealed record NoteInput(string Text);

/// <summary>The panel as MCP tools: every call runs as the request's user through the panel's policies.</summary>
public class McpTests
{
    private static Action<PanelBuilder> Panel(string title = "Tickets", string assign = "Assign") =>
        p =>
            p.Table<Ticket>(t =>
                    t.Title(title)
                        .Columns(x => x.Title, x => x.Status)
                        .Action(
                            "assign",
                            assign,
                            a =>
                                a.Confirm("Reassigns the ticket.")
                                    .Input<AssignInput>()
                                    .Field(i => i.Reason, f => f.Options("holiday", "load"))
                                    .Run<TestDb>(
                                        async (db, ctx) =>
                                        {
                                            ctx.Row.AssigneeId = ctx.Input.AssigneeId;
                                            await db.SaveChangesAsync(ctx.CancellationToken);
                                            ctx.Success($"Assigned for {ctx.Input.Reason}.");
                                        }
                                    )
                        )
                )
                .Form<NoteInput>(
                    "note",
                    f =>
                        f.Run(ctx =>
                        {
                            ctx.Success($"Noted: {ctx.Input.Text}");
                            return Task.CompletedTask;
                        })
                )
                .Dashboard(
                    "ops",
                    d =>
                        d.Row(r =>
                            r.Stat<TestDb, int>("Open", (db, ct) => db.Tickets.CountAsync(ct))
                        )
                );

    [Fact]
    public async Task Tools_read_write_act_submit_and_load_a_dashboard_through_the_panel()
    {
        await using var host = await PanelHost.StartAsync(
            Panel(),
            HostServer,
            map: a => a.MapMcp("/host-mcp")
        );
        await using var mcp = await host.ConnectMcpAsync();

        var assign = (await mcp.ListToolsAsync()).Single(t => t.Name == "ticket_assign");
        var reason = assign.JsonSchema.GetProperty("properties").GetProperty("Reason");
        Assert.Equal(
            ["holiday", "load"],
            reason.GetProperty("enum").EnumerateArray().Select(e => e.GetString())
        );
        Assert.Equal(
            ["key", "AssigneeId", "Reason"],
            assign.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
        );

        var key = Json(
                await mcp.CallToolAsync(
                    "create_ticket",
                    Args(("Title", "From MCP"), ("Status", "Open"))
                )
            )
            .GetProperty("key")
            .GetString()!;
        var page = Json(
            await mcp.CallToolAsync("list_ticket", Args(("search", "from"), ("page_size", 5)))
        );
        var listed = Assert.Single(page.GetProperty("rows").EnumerateArray());
        Assert.Equal(key, listed.GetProperty("key").GetString());
        Assert.False(listed.TryGetProperty("Notes", out _));
        // Agents send numbers and booleans as strings too.
        Assert.Single(
            Json(
                    await mcp.CallToolAsync(
                        "list_ticket",
                        Args(("page_size", "5"), ("descending", "true"))
                    )
                )
                .GetProperty("rows")
                .EnumerateArray()
        );

        Assert.Equal(
            "Updated.",
            Text(
                await mcp.CallToolAsync("update_ticket", Args(("key", key), ("Notes", "via agent")))
            )
        );
        // A confirmed action runs over MCP without asking: the call is the confirmation.
        Assert.Equal(
            "Assigned for load.",
            Text(
                await mcp.CallToolAsync(
                    "ticket_assign",
                    Args(("key", key), ("AssigneeId", 4), ("Reason", "load"))
                )
            )
        );
        var row = Json(await mcp.CallToolAsync("get_ticket", Args(("key", key))));
        Assert.Equal(
            ("From MCP", "via agent", 4),
            (
                row.GetProperty("Title").GetString(),
                row.GetProperty("Notes").GetString(),
                row.GetProperty("AssigneeId").GetInt32()
            )
        );
        Assert.Equal(
            "Noted: hello",
            Text(await mcp.CallToolAsync("form_note", Args(("Text", "hello"))))
        );
        var dashboard = Json(await mcp.CallToolAsync("dashboard_ops", Args()));
        Assert.Equal(
            1,
            dashboard.GetProperty("widgets").GetProperty("open").GetProperty("value").GetInt32()
        );

        Assert.Contains(
            "not a valid key",
            Text(await mcp.CallToolAsync("get_ticket", Args(("key", "abc"))))
        );
        Assert.Equal(
            "Deleted.",
            Text(await mcp.CallToolAsync("delete_ticket", Args(("key", key))))
        );
        Assert.Equal(
            $"Tickets has no row with the key '{key}'.",
            Text(await mcp.CallToolAsync("get_ticket", Args(("key", key))))
        );
        Assert.Contains(
            $"Tickets has no row with the key '{key}'.",
            Text(await mcp.CallToolAsync("delete_ticket", Args(("key", key))))
        );

        Assert.All(host.Audit, e => Assert.Equal(AdminSurface.Mcp, e.Surface));
        Assert.Equal(
            [
                AdminAuditOperation.Create,
                AdminAuditOperation.Update,
                AdminAuditOperation.Action,
                AdminAuditOperation.Form,
                AdminAuditOperation.Delete,
            ],
            host.Audit.Select(e => e.Operation)
        );

        // The host's own MCP endpoint shares the server and sees none of the panel's tools.
        await using var other = await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/host-mcp") },
                host.Http(null)
            )
        );
        Assert.Equal(["echo"], await ToolNamesAsync(other));
        Assert.Null(other.ServerInstructions);
        Assert.DoesNotContain("echo", await ToolNamesAsync(mcp));
    }

    private static void HostServer(IServiceCollection services) =>
        services.Configure<HttpServerTransportOptions>(transport =>
        {
            var next = transport.ConfigureSessionOptions;
            transport.ConfigureSessionOptions = async (http, mcp, ct) =>
            {
                if (http.Request.Path.StartsWithSegments("/host-mcp"))
                    mcp.ToolCollection =
                    [
                        McpServerTool.Create(() => "hi", new() { Name = "echo" }),
                    ];
                else if (next is not null)
                    await next(http, mcp, ct);
            };
        });

    [Fact]
    public async Task Every_call_asks_the_umbrella_and_host_policies()
    {
        await using var host = await PanelHost.StartAsync(Panel());
        await using var client = await host.ConnectMcpAsync();
        Assert.Contains("create_ticket", await ToolNamesAsync(client));

        // The host's policy decides per operation, so a refused write drops its tool.
        host.Policy.Allows = r => r is not TableRequest<Ticket> { Op: AdminOp.Create };
        Assert.DoesNotContain("create_ticket", await ToolNamesAsync(client));
        Assert.StartsWith(
            "Forbidden",
            Text(await client.CallToolAsync("create_ticket", Args(("Title", "x"))))
        );
        host.Policy.Allows = _ => true;

        // The umbrella policy is asked on every call: while the admin is out, so is every tool.
        host.Revoked["admin"] = true;
        await Assert.ThrowsAnyAsync<Exception>(async () => await client.ListToolsAsync());
        host.Revoked.Clear();
        Assert.Contains("list_ticket", await ToolNamesAsync(client));
    }

    [Fact]
    public async Task Search_and_related_rows_show_only_readable_tables()
    {
        await using var host = await PanelHost.StartAsync(p =>
            p.Table<Person>(t => t.Related<Ticket>(x => x.AssigneeId))
                .Table<Ticket>()
                .Form<NoteInput>(
                    "broken",
                    f =>
                        f.Field(
                                i => i.Text,
                                x =>
                                    x.Options<TestDb>(
                                        (_, _) =>
                                            throw new InvalidOperationException("options down")
                                    )
                            )
                            .Run(_ => { })
                )
        );
        await host.Db(async db =>
        {
            db.People.Add(new Person { Name = "Ada", Email = "ada@example.com" });
            db.Tickets.Add(new Ticket { Title = "Ada's printer", AssigneeId = 1 });
            return await db.SaveChangesAsync();
        });
        host.Policy.Allows = r => r is not TableRequest<Ticket>;
        await using var mcp = await host.ConnectMcpAsync();
        // A tool whose choices fail to load is still listed, and no ticket tool is.
        var tools = await ToolNamesAsync(mcp);
        Assert.Contains("form_broken", tools);
        Assert.DoesNotContain(tools, t => t.Contains("ticket"));

        var hits = Json(await mcp.CallToolAsync("search", Args(("text", "Ada"))));
        Assert.Equal(["person"], hits.EnumerateObject().Select(p => p.Name));
        var person = Json(await mcp.CallToolAsync("get_person", Args(("key", "1"))));
        Assert.False(
            person.TryGetProperty("related", out var related) && related.EnumerateObject().Any()
        );
    }

    private static async Task<IReadOnlyList<string>> ToolNamesAsync(McpClient client) =>
        (await client.ListToolsAsync()).Select(t => t.Name).Order().ToList();

    private static JsonElement Json(CallToolResult result)
    {
        Assert.False(result.IsError == true, Text(result));
        return JsonDocument.Parse(Text(result)).RootElement;
    }
}
