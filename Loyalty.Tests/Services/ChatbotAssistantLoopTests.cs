using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Dtos.Main;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.Business.Services.Implementations.Main;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Loyalty.Tests.Services;

/// <summary>
/// AI köməkçinin dövrəsi saxta Azure OpenAI cavabları ilə: tool çağırışı → cavab, streaming, təkrar cəhd,
/// paralel tool-lar, davam sualları, log.
/// </summary>
public class ChatbotAssistantLoopTests
{
    // ---- saxta Azure OpenAI ----

    private sealed class FakeAzure : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<JsonNode> Requests { get; } = new();

        public FakeAzure Then(Func<HttpResponseMessage> response)
        {
            _responses.Enqueue(response);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            return _responses.Dequeue()();
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public Factory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private static object ToolCallMessage(params (string Id, string Name, string Args)[] calls) => new
    {
        choices = new[]
        {
            new
            {
                finish_reason = "tool_calls",
                message = new
                {
                    role = "assistant",
                    content = (string?)null,
                    tool_calls = calls.Select(c => new
                    {
                        id = c.Id, type = "function", function = new { name = c.Name, arguments = c.Args }
                    }).ToArray()
                }
            }
        },
        usage = new { prompt_tokens = 100, completion_tokens = 10, total_tokens = 110 }
    };

    private static object TextMessage(string content, string finish = "stop") => new
    {
        choices = new[] { new { finish_reason = finish, message = new { role = "assistant", content } } },
        usage = new { prompt_tokens = 200, completion_tokens = 20, total_tokens = 220 }
    };

    private static HttpResponseMessage Sse(params string[] dataLines) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            string.Concat(dataLines.Select(d => $"data: {d}\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private static string Chunk(object delta, string? finish = null)
        => System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { delta, finish_reason = finish } } });

    // ---- sistem ----

    private sealed class Harness
    {
        public FakeAzure Azure { get; } = new();
        public Mock<IPlaceSearchService> Places { get; } = new();
        public Mock<IMenuSearchService> Menu { get; } = new();
        public Mock<IReferencePlaceService> Reference { get; } = new();
        public Mock<ICustomerAssistantTools> Customer { get; } = new();
        public Mock<IAssistantOfferSearch> Offers { get; } = new();
        public List<ChatLogEntry> Logged { get; } = new();
        public Guid LogId { get; } = Guid.NewGuid();

        public AzureOpenAiPlaceAssistantService Build()
        {
            var config = new Mock<IAzureOpenAiConfigProvider>();
            config.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                new AzureOpenAiConfig("https://fake.openai.azure.com", "key-1234567890", "gpt-test", "2025-04-01-preview", null, "test"));

            var log = new Mock<IChatbotLogService>();
            log.Setup(l => l.SaveAsync(It.IsAny<ChatLogEntry>()))
                .Callback<ChatLogEntry>(Logged.Add)
                .ReturnsAsync(LogId);

            var tenant = new Mock<ITenantProvider>();
            tenant.SetupGet(t => t.CurrentUserId).Returns("42");

            Reference.Setup(r => r.SearchAsync(It.IsAny<string[]>(), It.IsAny<string?>(), It.IsAny<int>(),
                    It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<GetAiReferencePlaceDto>());

            // Paralel tool-lar hərəsi öz scope-undan asılılıq götürür — eyni mock-lar qeydiyyatdadır.
            var services = new ServiceCollection();
            services.AddScoped(_ => Places.Object);
            services.AddScoped(_ => Menu.Object);
            services.AddScoped(_ => Reference.Object);
            services.AddScoped(_ => Customer.Object);
            services.AddScoped(_ => Offers.Object);
            var provider = services.BuildServiceProvider();

            return new AzureOpenAiPlaceAssistantService(
                new Factory(Azure), config.Object, Places.Object, Menu.Object, Reference.Object, Customer.Object,
                Offers.Object, log.Object, tenant.Object, provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<AzureOpenAiPlaceAssistantService>.Instance);
        }
    }

    private static ChatbotAskRequest Ask(string question) => new()
    {
        Messages = { new ChatMessageDto { Role = "user", Content = question } }
    };

    private static PlaceResultDto Place(int branchId, string name) => new() { BranchId = branchId, TenantId = 1, Name = name };

    // ---- testlər ----

    [Fact]
    public async Task ToolCallThenAnswer_ReturnsCardsSuggestionsAndWritesLog()
    {
        var h = new Harness();
        h.Places.Setup(p => p.SearchAsync(It.IsAny<PlaceSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaceResultDto> { Place(7, "Burger Baku"), Place(8, "Planet") });
        h.Azure
            .Then(() => Json(ToolCallMessage(("c1", "search_places", "{\"keywords\":[\"burger\"]}"))))
            .Then(() => Json(TextMessage("Burger Baku uyğundur.\n<<SUGGEST>> Burger Baku menyusu | Ən yaxını hansıdır")));

        var reply = await h.Build().AskAsync(Ask("burger harada var"));

        reply.Reply.Should().Be("Burger Baku uyğundur.");
        reply.Suggestions.Should().Equal("Burger Baku menyusu", "Ən yaxını hansıdır");
        reply.Places.Select(p => p.Name).Should().Equal("Burger Baku"); // yalnız cavabda adı keçən
        reply.LogId.Should().Be(h.LogId);

        var log = h.Logged.Should().ContainSingle().Subject;
        log.Question.Should().Be("burger harada var");
        log.UserId.Should().Be(42);
        log.Iterations.Should().Be(2);
        log.PromptTokens.Should().Be(300);
        log.CompletionTokens.Should().Be(30);
        log.Error.Should().BeNull();
        log.Streamed.Should().BeFalse();
        log.Tools.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "search_places", Count = 2 }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task SeveralToolCalls_RunInParallel_AndResultsKeepCallOrder()
    {
        var h = new Harness();
        var bothStarted = new TaskCompletionSource();
        var started = 0;
        async Task<T> Gate<T>(T result)
        {
            if (Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
            // Ardıcıl icrada ikinci tool heç vaxt başlamazdı və bu gözləmə vaxt aşımına düşərdi.
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return result;
        }

        h.Places.Setup(p => p.SearchAsync(It.IsAny<PlaceSearchQuery>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gate(new List<PlaceResultDto> { Place(7, "Burger Baku") }));
        h.Menu.Setup(m => m.SearchAsync(It.IsAny<MenuItemSearchQuery>(), It.IsAny<CancellationToken>()))
            .Returns(() => Gate(new List<MenuItemResultDto>()));
        h.Azure
            .Then(() => Json(ToolCallMessage(
                ("c1", "search_places", "{\"keywords\":[\"burger\"]}"),
                ("c2", "search_menu_items", "{\"keywords\":[\"burger\"]}"))))
            .Then(() => Json(TextMessage("Burger Baku.")));

        var reply = await h.Build().AskAsync(Ask("burger"));

        reply.Reply.Should().Be("Burger Baku.");
        // Modelə qayıdan tool mesajları çağırış sırası ilə
        var second = h.Azure.Requests[1]["messages"]!.AsArray();
        second.Where(m => (string?)m!["role"] == "tool").Select(m => (string?)m!["tool_call_id"])
            .Should().Equal("c1", "c2");
        // Ardıcıl icrada gözləmə vaxt aşımına düşər və tool "tool_failed" qaytarardı.
        second.Where(m => (string?)m!["role"] == "tool").Select(m => (string?)m!["content"])
            .Should().NotContain(c => c!.Contains("tool_failed"));
        h.Logged.Single().Tools.Select(t => t.Name).Should().Equal("search_places", "search_menu_items");
    }

    [Fact]
    public async Task Streaming_EmitsStatusThenText_HidesSuggestionLine()
    {
        var h = new Harness();
        h.Offers.Setup(o => o.SearchAsync(It.IsAny<string[]>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<OfferResultDto> { new() { Place = "Planet", Title = "20% endirim" } });
        h.Azure
            // tool çağırışı parçalara bölünmüş arqumentlərlə gəlir
            .Then(() => Sse(
                "{\"choices\":[]}",
                Chunk(new { tool_calls = new[] { new { index = 0, id = "c1", function = new { name = "search_offers", arguments = "" } } } }),
                Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = "{\"place" } } } }),
                Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = "Name\":\"Planet\"}" } } } }),
                Chunk(new { }, "tool_calls"),
                "{\"choices\":[],\"usage\":{\"prompt_tokens\":50,\"completion_tokens\":5,\"total_tokens\":55}}"))
            .Then(() => Sse(
                Chunk(new { content = "Planet-də " }),
                Chunk(new { content = "20% endirim var.\n<<SUG" }),
                Chunk(new { content = "GEST>> Planet menyusu | Başqa kampaniyalar" }),
                Chunk(new { }, "stop")));

        var events = new List<AssistantStreamEvent>();
        var reply = await h.Build().AskStreamAsync(Ask("Planet-də kampaniya var?"), e => { events.Add(e); return Task.CompletedTask; });

        events[0].Should().BeEquivalentTo(new { Type = "status", Kind = "offers" }, o => o.ExcludingMissingMembers());
        string.Concat(events.Where(e => e.Type == "delta").Select(e => e.Text))
            .Should().Be("Planet-də 20% endirim var.\n");
        events.Should().NotContain(e => e.Type == "reset");

        reply.Reply.Should().Be("Planet-də 20% endirim var.");
        reply.Suggestions.Should().Equal("Planet menyusu", "Başqa kampaniyalar");

        h.Offers.Verify(o => o.SearchAsync(It.IsAny<string[]>(), "Planet", It.IsAny<int>(), It.IsAny<CancellationToken>()));
        ((bool?)h.Azure.Requests[0]["stream"]).Should().BeTrue();
        var log = h.Logged.Single();
        log.Streamed.Should().BeTrue();
        log.PromptTokens.Should().Be(50);
    }

    [Fact]
    public async Task Retries429_ThenSucceeds()
    {
        var h = new Harness();
        h.Azure
            .Then(() =>
            {
                var r = Json(new { error = "rate" }, HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10));
                return r;
            })
            .Then(() => Json(TextMessage("Salam!")));

        var reply = await h.Build().AskAsync(Ask("salam"));

        reply.Reply.Should().Be("Salam!");
        h.Azure.Requests.Should().HaveCount(2);
        h.Logged.Single().Error.Should().BeNull();
    }

    [Fact]
    public async Task NonRetryableError_ReturnsFriendlyReply_AndLogsStatus()
    {
        var h = new Harness();
        h.Azure.Then(() => Json(new { error = "bad" }, HttpStatusCode.BadRequest));

        var reply = await h.Build().AskAsync(Ask("salam"));

        reply.Reply.Should().Contain("müvəqqəti xəta");
        h.Azure.Requests.Should().HaveCount(1);
        h.Logged.Single().Error.Should().Be("http_400");
    }

    [Fact]
    public async Task LastIteration_ForbidsTools_SoCollectedResultsAreAnswered()
    {
        var h = new Harness();
        h.Places.Setup(p => p.SearchAsync(It.IsAny<PlaceSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PlaceResultDto> { Place(7, "Burger Baku") });
        for (var i = 0; i < 4; i++)
            h.Azure.Then(() => Json(ToolCallMessage(("c", "search_places", "{\"keywords\":[\"burger\"]}"))));
        h.Azure.Then(() => Json(TextMessage("Burger Baku.")));

        var reply = await h.Build().AskAsync(Ask("burger"));

        reply.Reply.Should().Be("Burger Baku.");
        h.Azure.Requests.Take(4).Should().OnlyContain(r => (string?)r["tool_choice"] == "auto");
        ((string?)h.Azure.Requests[4]["tool_choice"]).Should().Be("none");
        h.Logged.Single().Error.Should().BeNull();
    }

    [Fact]
    public async Task EmptyAnswerAtTokenLimit_IsReportedAsLengthError()
    {
        var h = new Harness();
        h.Azure.Then(() => Json(TextMessage("", "length")));

        var reply = await h.Build().AskAsync(Ask("salam"));

        reply.Reply.Should().NotBeEmpty();
        h.Logged.Single().Error.Should().Be("length");
    }
}
