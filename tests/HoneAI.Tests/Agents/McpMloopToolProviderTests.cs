using HoneAI.Agents.Mcp;
using IronHive.Agent.Mcp;
using Microsoft.Extensions.AI;
using Xunit;

namespace HoneAI.Agents.Tests;

public class McpMloopToolProviderTests
{
    [Fact]
    public void BuildConfig_uses_stdio_node_with_entry_path()
    {
        var config = McpMloopToolProvider.BuildConfig("/x/mcp/build/index.js", null);

        Assert.Equal(McpTransportType.Stdio, config.Transport);
        Assert.Equal("node", config.Command);
        Assert.NotNull(config.Arguments);
        Assert.Single(config.Arguments!);
        Assert.Equal("/x/mcp/build/index.js", config.Arguments![0]);
    }

    [Fact]
    public void BuildConfig_passes_mloop_path_via_environment()
    {
        var config = McpMloopToolProvider.BuildConfig("/x/index.js", "C:/lib/mloop.exe");

        Assert.NotNull(config.Environment);
        Assert.Equal("C:/lib/mloop.exe", config.Environment!["MLOOP_PATH"]);
    }

    [Fact]
    public void BuildConfig_omits_environment_when_no_mloop_path()
    {
        var config = McpMloopToolProvider.BuildConfig("/x/index.js", null);
        Assert.Null(config.Environment);
    }

    [Theory]
    [InlineData(false, "secret-value-of-the-app")]
    [InlineData(true, "")]
    public async Task The_process_is_started_without_the_variables_it_is_told_to_leave_out(bool withhold, string expected)
    {
        // A server of one tool, in plain node, that answers with what it sees of the variable.
        const string Server = """
            const rl = require('readline').createInterface({ input: process.stdin });
            const send = (id, result) => console.log(JSON.stringify({ jsonrpc: '2.0', id, result }));
            rl.on('line', line => {
              const m = JSON.parse(line);
              if (m.method === 'initialize') send(m.id, { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 's', version: '1' } });
              else if (m.method === 'tools/list') send(m.id, { tools: [{ name: 'seen', inputSchema: { type: 'object' } }] });
              else if (m.method === 'tools/call') send(m.id, { content: [{ type: 'text', text: '[' + (process.env.HONEAI_TEST_KEY || '') + ']' }] });
              else if (m.id !== undefined) console.log(JSON.stringify({ jsonrpc: '2.0', id: m.id, error: { code: -32601, message: 'Method not found' } }));
            });
            """;
        Assert.SkipUnless(NodeRuns(), "node is not on this machine");
        var entry = Path.Combine(Path.GetTempPath(), $"honeai-mcp-{Guid.NewGuid():N}.js");
        await File.WriteAllTextAsync(entry, Server, TestContext.Current.CancellationToken);
        Environment.SetEnvironmentVariable("HONEAI_TEST_KEY", "secret-value-of-the-app");
        try
        {
            await using var provider = new McpMloopToolProvider(entry, withheldEnvironmentVariables: withhold ? ["HONEAI_TEST_KEY"] : null);
            var tool = Assert.IsType<AIFunction>(Assert.Single(await provider.GetToolsAsync(TestContext.Current.CancellationToken)), exactMatch: false);

            var answer = await tool.InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Contains($"[{expected}]", System.Text.Json.JsonSerializer.Serialize(answer), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HONEAI_TEST_KEY", null);
            File.Delete(entry);
        }
    }

    private static bool NodeRuns()
    {
        try
        {
            using var node = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "--version") { RedirectStandardOutput = true });
            node!.WaitForExit();
            return node.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [Fact]
    public void EnsureToolsLoaded_throws_when_mcp_exposes_no_tools()
    {
        IReadOnlyList<AITool> empty = [];

        var ex = Assert.Throws<InvalidOperationException>(
            () => McpMloopToolProvider.EnsureToolsLoaded(empty, "/x/mcp/build/index.js"));

        // Message must name the offending entry so the operator can diagnose the silent-empty start.
        Assert.Contains("/x/mcp/build/index.js", ex.Message);
    }

    [Fact]
    public void EnsureToolsLoaded_returns_tools_when_present()
    {
        IReadOnlyList<AITool> tools = [AIFunctionFactory.Create(() => "ok", "mloop_info")];

        var result = McpMloopToolProvider.EnsureToolsLoaded(tools, "/x/index.js");

        Assert.Same(tools, result);
    }
}
