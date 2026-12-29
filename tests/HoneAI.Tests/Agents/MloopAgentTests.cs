using HoneAI.Agents.Tests.Fakes;
using Microsoft.Extensions.AI;
using Xunit;

namespace HoneAI.Agents.Tests;

public class MloopAgentTests
{
    // HoneAI.Agents is persona-neutral: the consumer always supplies the system prompt. A marker
    // stands in for what HoneAI.Core RolePersona would produce, so we can assert verbatim pass-through.
    private const string Persona = "PERSONA-MARKER: MLOps 어시스턴트, mloop_train 사용, 프로젝트 C:/kamp/seq004";

    private static MloopAgentOptions Opts(IChatClient client) => new()
    {
        ChatClient = client,
        SystemPrompt = Persona,
    };

    [Fact]
    public async Task RunAsync_returns_assistant_content()
    {
        var agent = await MloopAgent.CreateAsync(Opts(new CapturingChatClient()), new StubToolProvider());

        var response = await agent.RunAsync("이 데이터로 모델 만들어줘");

        Assert.Equal("OK", response.Content);
    }

    [Fact]
    public async Task CreateAsync_injects_supplied_persona_and_wires_tools()
    {
        var capturing = new CapturingChatClient();
        var agent = await MloopAgent.CreateAsync(Opts(capturing), new StubToolProvider());

        await agent.RunAsync("시작");

        // 소비자가 공급한 페르소나가 첫 시스템 메시지로 verbatim 주입됨(엔진은 페르소나-중립).
        var system = Assert.Single(capturing.LastMessages!, m => m.Role == ChatRole.System);
        Assert.Equal(Persona, system.Text);

        // MCP 도구가 루프에 전달됨.
        Assert.NotNull(capturing.LastOptions?.Tools);
        Assert.Contains(capturing.LastOptions!.Tools!, t => t.Name == "mloop_info_stub");
    }

    [Fact]
    public async Task A_model_that_repeats_one_call_is_stopped_not_followed()
    {
        var runs = 0;
        var agent = await MloopAgent.CreateAsync(
            Opts(new ScriptedChatClient(n => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{n}", "status", new Dictionary<string, object?>())])))),
            new OneTool(AIFunctionFactory.Create(() => { runs++; return "nothing new"; }, "status")));

        var response = await agent.RunAsync("상태를 보여줘", TestContext.Current.CancellationToken);

        Assert.Equal("ToolTerminated", response.StopReason.ToString());
        Assert.InRange(runs, 1, 5);
    }

    [Fact]
    public async Task A_dropped_request_is_sent_again_and_the_tool_runs_once()
    {
        var runs = 0;
        var client = new ScriptedChatClient(n => n switch
        {
            1 => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "train", new Dictionary<string, object?>())])),
            2 => throw new HttpRequestException("dropped", null, System.Net.HttpStatusCode.ServiceUnavailable),
            _ => new(new ChatMessage(ChatRole.Assistant, "끝")),
        });
        var agent = await MloopAgent.CreateAsync(Opts(client), new OneTool(AIFunctionFactory.Create(() => { runs++; return "trained"; }, "train")));

        var response = await agent.RunAsync("학습해줘", TestContext.Current.CancellationToken);

        Assert.Equal("끝", response.Content);
        Assert.Equal((1, 3), (runs, client.Requests));
    }

    [Fact]
    public async Task A_conversation_longer_than_the_window_is_sent_shortened_and_goes_on()
    {
        var sent = new List<int>();
        var client = new RecordingChatClient(messages => sent.Add(messages.Sum(m => m.Text.Length)));
        var agent = await MloopAgent.CreateAsync(
            new MloopAgentOptions { ChatClient = client, SystemPrompt = Persona, MaxContextTokens = 4_000 }, new StubToolProvider());

        // Each turn adds an answer of about 1,000 tokens: twelve of them are three windows.
        for (var turn = 0; turn < 12; turn++)
            Assert.StartsWith("answer", (await agent.RunAsync($"질문 {turn}", TestContext.Current.CancellationToken)).Content, StringComparison.Ordinal);

        Assert.True(sent.Max() < 4_000 * 5, $"a request of {sent.Max()} characters went to a window of 4,000 tokens");
        Assert.True(sent[^1] < 12 * RecordingChatClient.AnswerLength / 2, "the last request still holds most of the conversation");
    }

    [Fact]
    public async Task A_conversation_that_fits_is_sent_as_it_is()
    {
        IReadOnlyList<ChatMessage> last = [];
        var client = new RecordingChatClient(messages => last = messages);
        var agent = await MloopAgent.CreateAsync(
            new MloopAgentOptions { ChatClient = client, SystemPrompt = Persona, MaxContextTokens = 200_000 }, new StubToolProvider());

        for (var turn = 0; turn < 8; turn++)
            await agent.RunAsync($"질문 {turn}", TestContext.Current.CancellationToken);

        // The persona, seven turns of a question and an answer, and the eighth question: no reminder, nothing shortened.
        Assert.Equal(1 + 7 * 2 + 1, last.Count);
        Assert.Equal(Persona, Assert.Single(last, m => m.Role == ChatRole.System).Text);
        Assert.All(last.Where(m => m.Role == ChatRole.Assistant), m => Assert.Equal(RecordingChatClient.AnswerLength, m.Text.Length));
    }

    /// <summary>Shows each request to <paramref name="seen"/> and answers with a long text.</summary>
    private sealed class RecordingChatClient(Action<IReadOnlyList<ChatMessage>> seen) : IChatClient
    {
        private static readonly string Answer = "answer " + string.Concat(Enumerable.Range(0, 800).Select(i => $"w{i % 90} "));
        public static int AnswerLength => Answer.Length;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            seen([.. messages]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Answer)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class OneTool(AITool tool) : HoneAI.Agents.Mcp.IMloopToolProvider
    {
        public Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AITool>>([tool]);
    }

    /// <summary>Answers the n-th request (from 1) with what the script gives for it.</summary>
    private sealed class ScriptedChatClient(Func<int, ChatResponse> script) : IChatClient
    {
        public int Requests { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(script(++Requests));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
