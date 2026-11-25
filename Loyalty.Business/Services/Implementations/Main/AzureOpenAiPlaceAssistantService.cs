using Loyalty.Business.Helpers;
using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Services.Abstractions.Main;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.Business.Services.Implementations.Main
{
    /// <summary>
    /// Azure OpenAI (chat completions + function calling) üzərində chatbot beyni.
    /// Raw HTTP — əlavə NuGet asılılığı yoxdur. Provider dəyişmək = yalnız bu faylı əvəz etmək.
    /// </summary>
    public class AzureOpenAiPlaceAssistantService : IPlaceAssistantService
    {
        public const string HttpClientName = "azure-openai";

        private readonly IHttpClientFactory _httpFactory;
        private readonly IAzureOpenAiConfigProvider _aiConfig;
        private readonly ICustomerAssistantTools _customerTools;
        private readonly IChatbotLogService _chatLog;
        private readonly ITenantProvider _tenantProvider;
        private readonly IServiceScopeFactory _scopes;
        private readonly ToolDeps _deps;
        private readonly ILogger<AzureOpenAiPlaceAssistantService> _logger;

        private const int MaxToolIterations = 5;

        public AzureOpenAiPlaceAssistantService(
            IHttpClientFactory httpFactory,
            IAzureOpenAiConfigProvider aiConfig,
            IPlaceSearchService placeSearch,
            IMenuSearchService menuSearch,
            IReferencePlaceService referencePlace,
            ICustomerAssistantTools customerTools,
            IAssistantOfferSearch offerSearch,
            IChatbotLogService chatLog,
            ITenantProvider tenantProvider,
            IServiceScopeFactory scopes,
            ILogger<AzureOpenAiPlaceAssistantService> logger)
        {
            _httpFactory = httpFactory;
            _aiConfig = aiConfig;
            _customerTools = customerTools;
            _chatLog = chatLog;
            _tenantProvider = tenantProvider;
            _scopes = scopes;
            _deps = new ToolDeps(placeSearch, menuSearch, referencePlace, customerTools, offerSearch);
            _logger = logger;
        }

        public Task<AssistantReply> AskAsync(ChatbotAskRequest request, CancellationToken ct = default)
            => AskCoreAsync(request, trace: null, isAuthOverride: null, emit: null, ct);

        public Task<AssistantReply> AskStreamAsync(
            ChatbotAskRequest request, Func<AssistantStreamEvent, Task> emit, CancellationToken ct = default)
            => AskCoreAsync(request, trace: null, isAuthOverride: null, emit, ct);

        /// <summary>
        /// Super admin simulyasiyası: EYNİ pipeline (AskCoreAsync) + hər mərhələnin trace-i.
        /// Prod yolu üçün sıfır risk — trace null olduqda davranış dəyişmir. Simulyasiya loga yazılmır.
        /// </summary>
        public async Task<ChatbotSimulationResult> SimulateAsync(ChatbotSimulateRequest request, CancellationToken ct = default)
        {
            var trace = new SimulationTrace();
            var swTotal = Stopwatch.StartNew();
            AssistantReply reply;
            try
            {
                reply = await AskCoreAsync(request, trace, request.ForceAnonymous ? false : (bool?)null, emit: null, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Chatbot simulate failed");
                trace.Error ??= ex.Message;
                reply = new AssistantReply { Reply = $"Simulyasiya xətası: {ex.Message}" };
            }
            trace.TotalDurationMs = swTotal.ElapsedMilliseconds;
            return new ChatbotSimulationResult { Reply = reply, Trace = trace };
        }

        /// <summary>Bir sorğunun ölçüləri — sonda loga yazılır.</summary>
        private sealed class RunStats
        {
            public int Iterations;
            public int PromptTokens;
            public int CompletionTokens;
            public string? Error;
            public string? Deployment;
            public bool IsAuth;
            public List<ChatLogToolDto> Tools { get; } = new();
        }

        /// <summary>Dövrəni işlədir, real sorğularda (trace yoxdur) nəticəni loga yazır.</summary>
        private async Task<AssistantReply> AskCoreAsync(
            ChatbotAskRequest request, SimulationTrace? trace, bool? isAuthOverride,
            Func<AssistantStreamEvent, Task>? emit, CancellationToken ct)
        {
            var run = new RunStats();
            var sw = Stopwatch.StartNew();
            AssistantReply reply;
            try
            {
                reply = await RunLoopAsync(request, trace, isAuthOverride, emit, run, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // istifadəçi bağlantını kəsdi — cavab verəcək kimsə yoxdur
            }
            catch (Exception ex) when (trace is null)
            {
                _logger.LogError(ex, "Chatbot ask failed");
                run.Error ??= "exception";
                reply = new AssistantReply { Reply = "AI köməkçidə müvəqqəti xəta oldu, bir azdan yenidən yoxlayın." };
            }

            if (trace is null)
            {
                var question = request.Messages?
                    .LastOrDefault(m => !string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))?.Content;
                reply.LogId = await _chatLog.SaveAsync(new ChatLogEntry
                {
                    Question = question ?? string.Empty,
                    Reply = reply.Reply,
                    UserId = int.TryParse(_tenantProvider.CurrentUserId, out var uid) && uid > 0 ? uid : null,
                    IsAuth = run.IsAuth,
                    HasGeo = request.Lat.HasValue && request.Lng.HasValue,
                    Streamed = emit is not null,
                    Iterations = run.Iterations,
                    PromptTokens = run.PromptTokens,
                    CompletionTokens = run.CompletionTokens,
                    DurationMs = (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue),
                    PlacesCount = reply.Places.Count,
                    Error = run.Error,
                    Deployment = run.Deployment,
                    Tools = run.Tools
                });
            }
            return reply;
        }

        private async Task<AssistantReply> RunLoopAsync(
            ChatbotAskRequest request, SimulationTrace? trace, bool? isAuthOverride,
            Func<AssistantStreamEvent, Task>? emit, RunStats run, CancellationToken ct)
        {
            // Mənbə: DB AppSettings (ai.openai.*) → config (AzureOpenAI:X / AZURE_OPENAI_X). Bax AzureOpenAiConfigProvider.
            var ai = await _aiConfig.GetAsync(ct);
            var endpoint = ai.Endpoint;
            var apiKey = ai.ApiKey;
            var deployment = ai.Deployment;
            var apiVersion = ai.ApiVersion ?? "2024-08-01-preview";
            run.Deployment = deployment;

            bool isAuth = isAuthOverride ?? _customerTools.IsAuthenticated;
            run.IsAuth = isAuth;

            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(deployment))
            {
                _logger.LogWarning("AzureOpenAI not configured; chatbot disabled.");
                if (trace is not null) trace.Error = "not_configured";
                run.Error = "not_configured";
                return new AssistantReply { Reply = "AI köməkçi hazırda əlçatan deyil." };
            }

            // Endpoint-i baza host-a normalize et — istifadəçi tam URL (path/query ilə)
            // yapışdırsa belə yalnız `scheme://host` istifadə olunur (cüt-yol 404 qarşısı).
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var epUri))
                endpoint = $"{epUri.Scheme}://{epUri.Authority}";

            var systemPrompt = BuildSystemPrompt(isAuth);
            var messages = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt }
            };
            foreach (var m in request.Messages ?? new List<ChatMessageDto>())
            {
                var role = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                messages.Add(new JsonObject { ["role"] = role, ["content"] = m.Content ?? string.Empty });
            }

            var tools = BuildTools(isAuth);
            var collectedPlaces = new List<PlaceResultDto>();

            var url = $"{endpoint.TrimEnd('/')}/openai/deployments/{deployment}/chat/completions?api-version={apiVersion}";
            var client = _httpFactory.CreateClient(HttpClientName);

            // reasoning_effort env-konfiqurativ (model dəyişəndə koda toxunmadan).
            // Bəzi gpt-5 deployment-ləri function tools ilə yalnız "none" qəbul edir
            // (chat/completions): '400 ... use reasoning_effort none'. Ona görə default "none".
            // Tam çıxarmaq üçün env dəyərini "omit" et.
            var reasoningEffort = ai.ReasoningEffort ?? "none";

            if (trace is not null)
            {
                trace.IsAuth = isAuth;
                trace.SystemPrompt = systemPrompt;
                trace.ToolSchemasJson = tools.ToJsonString();
                trace.Config = new SimulationConfig
                {
                    Endpoint = endpoint!,
                    Deployment = deployment!,
                    ApiVersion = apiVersion,
                    ReasoningEffort = reasoningEffort,
                    ApiKeyMasked = MaskKey(apiKey!)
                };
            }
            int traceMsgCount = 0;

            for (int iter = 0; iter < MaxToolIterations; iter++)
            {
                run.Iterations = iter + 1;

                // Son iterasiyada tool qadağandır: model topladığı nəticələrlə cavab yazmalıdır
                // (əvvəl limitə çatanda toplanan hər şey atılırdı).
                bool lastIteration = iter == MaxToolIterations - 1;

                // gpt-5 / reasoning modelləri: `max_tokens` yerinə `max_completion_tokens`,
                // `temperature` yalnız default (1). Köhnə gpt-4o üçün də bu formatı işlədirik.
                var body = new JsonObject
                {
                    ["messages"] = messages.DeepClone(),
                    ["tools"] = tools.DeepClone(),
                    ["tool_choice"] = lastIteration ? "none" : "auto",
                    ["max_completion_tokens"] = 1200
                };
                if (!string.Equals(reasoningEffort, "omit", StringComparison.OrdinalIgnoreCase))
                    body["reasoning_effort"] = reasoningEffort;

                // Trace: bu iterasiyada modelə gedən YENİ mesajlar (delta) + vaxt ölçümü
                SimulationIteration? traceIter = null;
                Stopwatch? swIter = null;
                if (trace is not null)
                {
                    var delta = new JsonArray();
                    for (int i = traceMsgCount; i < messages.Count; i++)
                        delta.Add(messages[i]!.DeepClone());
                    traceMsgCount = messages.Count;
                    traceIter = new SimulationIteration { Index = iter, RequestMessagesDeltaJson = delta.ToJsonString() };
                    trace.Iterations.Add(traceIter);
                    swIter = Stopwatch.StartNew();
                }

                // Streaming: mətn parçaları gəldikcə app-a ötürülür; davam sualları sətri (marker) gizlədilir.
                SuggestionStreamFilter? filter = emit is null ? null : new SuggestionStreamFilter();
                bool textEmitted = false;
                Func<string, Task>? onText = null;
                if (emit is not null)
                {
                    onText = async piece =>
                    {
                        var safe = filter!.Append(piece);
                        if (safe.Length == 0) return;
                        textEmitted = true;
                        await emit(AssistantStreamEvent.Delta(safe));
                    };
                }

                var turn = await CallModelAsync(client, url, apiKey!, body, onText, ct);

                run.PromptTokens += turn.PromptTokens;
                run.CompletionTokens += turn.CompletionTokens;

                if (traceIter is not null)
                {
                    traceIter.HttpStatus = turn.Status;
                    traceIter.DurationMs = swIter!.ElapsedMilliseconds;
                }

                if (turn.Status is < 200 or >= 300)
                {
                    _logger.LogError("AzureOpenAI error {Status}: {Body}", turn.Status, turn.ErrorBody);
                    if (traceIter is not null) traceIter.ErrorBody = turn.ErrorBody;
                    if (trace is not null) trace.Error = "http_error";
                    run.Error = $"http_{turn.Status}";
                    return new AssistantReply { Reply = "AI köməkçidə müvəqqəti xəta oldu, bir azdan yenidən yoxlayın." };
                }

                var message = turn.Message;
                if (message is null)
                {
                    if (trace is not null) trace.Error = "no_message";
                    run.Error = "no_message";
                    return new AssistantReply { Reply = "Cavab alına bilmədi." };
                }

                if (traceIter is not null)
                {
                    traceIter.RawModelMessageJson = message.ToJsonString();
                    traceIter.Usage = new SimulationUsage
                    {
                        PromptTokens = turn.PromptTokens,
                        CompletionTokens = turn.CompletionTokens,
                        TotalTokens = turn.TotalTokens
                    };
                }

                var toolCalls = message["tool_calls"] as JsonArray;
                if (toolCalls is null || toolCalls.Count == 0)
                {
                    var raw = GetString(message["content"]) ?? string.Empty;
                    var (content, suggestions) = AssistantSuggestions.Split(raw);

                    if (emit is not null)
                    {
                        var rest = filter!.Flush();
                        if (rest.Length > 0) await emit(AssistantStreamEvent.Delta(rest));
                    }

                    if (content.Length == 0)
                    {
                        // Token limiti cavab yazılmadan bitib (reasoning modellərində olur) və ya model boş qaytarıb.
                        run.Error = turn.FinishReason == "length" ? "length" : "empty";
                        if (trace is not null) trace.Error = run.Error;
                        content = "Cavab alına bilmədi, zəhmət olmasa sualı bir az fərqli yazın.";
                        suggestions.Clear();
                    }

                    if (traceIter is not null) traceIter.Content = content;
                    // Kartlar cavabı izləsin: yalnız adı cavabda keçən məkanlar, cavabdakı sıra ilə
                    var cards = ReplyCardFilter.Filter(collectedPlaces, content);
                    if (trace is not null)
                    {
                        trace.FinalReply = content;
                        trace.Places = cards;
                    }
                    return new AssistantReply { Reply = content, Places = cards, Suggestions = suggestions };
                }

                // Model tool çağırışından əvvəl mətn yazıbsa (qadağandır, amma ola bilər) — app onu silsin.
                if (emit is not null)
                {
                    if (textEmitted) await emit(AssistantStreamEvent.Reset());
                    await emit(AssistantStreamEvent.Status(StatusKind(toolCalls)));
                }

                // Assistant tool-call mesajını olduğu kimi geri əlavə et.
                messages.Add(message.DeepClone());

                var calls = toolCalls.Select(tcNode =>
                {
                    var tc = tcNode!.AsObject();
                    var fn = tc["function"] as JsonObject;
                    return (
                        Id: GetString(tc["id"]) ?? "",
                        Name: GetString(fn?["name"]) ?? "",
                        Args: GetString(fn?["arguments"]) ?? "{}");
                }).ToList();

                // Tool-lar bir-birindən asılı deyil. Birdən çoxdursa paralel işləyir — hərəsi öz DI scope-unda,
                // çünki axtarış servisləri eyni scoped DbContext-i paylaşır və o, paralel sorğunu dəstəkləmir.
                ToolOutcome[] outcomes;
                if (calls.Count == 1)
                {
                    outcomes = new[] { await RunToolAsync(_deps, calls[0].Name, calls[0].Args, request, isAuth, ct) };
                }
                else
                {
                    outcomes = await Task.WhenAll(calls.Select(async c =>
                    {
                        await using var scope = _scopes.CreateAsyncScope();
                        var sp = scope.ServiceProvider;
                        var deps = new ToolDeps(
                            sp.GetRequiredService<IPlaceSearchService>(),
                            sp.GetRequiredService<IMenuSearchService>(),
                            sp.GetRequiredService<IReferencePlaceService>(),
                            sp.GetRequiredService<ICustomerAssistantTools>(),
                            sp.GetRequiredService<IAssistantOfferSearch>());
                        return await RunToolAsync(deps, c.Name, c.Args, request, isAuth, ct);
                    }));
                }

                for (int i = 0; i < calls.Count; i++)
                {
                    var call = calls[i];
                    var outcome = outcomes[i];

                    foreach (var p in outcome.Places)
                    {
                        bool exists = p.NotInApp
                            ? collectedPlaces.Any(x => x.NotInApp && x.Name == p.Name)
                            : collectedPlaces.Any(x => x.BranchId == p.BranchId);
                        if (!exists) collectedPlaces.Add(p);
                    }

                    run.Tools.Add(new ChatLogToolDto
                    {
                        Name = call.Name,
                        Args = call.Args.Length <= 500 ? call.Args : call.Args[..500],
                        Ms = outcome.Ms,
                        Count = outcome.Count
                    });

                    traceIter?.ToolCalls.Add(new SimulationToolCall
                    {
                        Name = call.Name,
                        ArgumentsJson = call.Args,
                        ResultJson = outcome.Json,
                        DurationMs = outcome.Ms
                    });

                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = call.Id,
                        ["content"] = outcome.Json
                    });
                }
            }

            // Buraya düşmək olmaz: son iterasiyada tool_choice="none" olduğu üçün model mətn qaytarmalıdır.
            if (trace is not null)
            {
                trace.Error = "max_iterations";
                trace.Places = collectedPlaces;
            }
            run.Error = "max_iterations";
            return new AssistantReply
            {
                Reply = "Sorğunu tam emal edə bilmədim, zəhmət olmasa daha dəqiq yazın.",
                Places = collectedPlaces
            };
        }

        /// <summary>App-da "nə axtarılır" statusu üçün tool qrupunun adı.</summary>
        private static string StatusKind(JsonArray toolCalls)
        {
            var names = toolCalls
                .Select(t => GetString((t as JsonObject)?["function"]?["name"]) ?? "")
                .ToList();
            if (names.Any(n => n.StartsWith("get_my_", StringComparison.Ordinal))) return "account";
            if (names.Any(n => n == "search_offers")) return "offers";
            if (names.Any(n => n.Contains("menu", StringComparison.Ordinal))) return "menu";
            return "places";
        }

        // ---------------------------------------------------------------------------------------
        // Model çağırışı (retry + streaming)
        // ---------------------------------------------------------------------------------------

        private sealed class ModelTurn
        {
            public int Status;
            public string? ErrorBody;
            public JsonObject? Message;
            public string? FinishReason;
            public int PromptTokens;
            public int CompletionTokens;
            public int TotalTokens;
        }

        private const int MaxModelRetries = 2;

        /// <summary>
        /// Bir chat/completions çağırışı. 429 və 5xx-də qısa fasilə ilə təkrar cəhd edir (Retry-After-a hörmət edir).
        /// <paramref name="onText"/> verilibsə streaming rejimində işləyir və mətn parçalarını ötürür.
        /// </summary>
        private async Task<ModelTurn> CallModelAsync(
            HttpClient client, string url, string apiKey, JsonObject body,
            Func<string, Task>? onText, CancellationToken ct)
        {
            bool streaming = onText is not null;
            bool includeUsage = streaming;

            for (int attempt = 0; ; attempt++)
            {
                var payload = (JsonObject)body.DeepClone();
                if (streaming)
                {
                    payload["stream"] = true;
                    if (includeUsage)
                        payload["stream_options"] = new JsonObject { ["include_usage"] = true };
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("api-key", apiKey);

                HttpResponseMessage resp;
                try
                {
                    resp = await client.SendAsync(req,
                        streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
                }
                catch (HttpRequestException ex) when (attempt < MaxModelRetries)
                {
                    _logger.LogWarning(ex, "AzureOpenAI request failed (attempt {Attempt}); retrying.", attempt + 1);
                    await Task.Delay(RetryDelay(attempt, null), ct);
                    continue;
                }

                using (resp)
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        var errorBody = await resp.Content.ReadAsStringAsync(ct);
                        var status = (int)resp.StatusCode;

                        // Köhnə api-version stream_options tanımaya bilər — onsuz bir dəfə də yoxla.
                        if (status == 400 && includeUsage && errorBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
                        {
                            includeUsage = false;
                            attempt--;
                            continue;
                        }

                        bool retryable = status == 429 || status >= 500;
                        if (retryable && attempt < MaxModelRetries)
                        {
                            _logger.LogWarning("AzureOpenAI {Status} (attempt {Attempt}); retrying.", status, attempt + 1);
                            await Task.Delay(RetryDelay(attempt, resp.Headers.RetryAfter?.Delta), ct);
                            continue;
                        }
                        return new ModelTurn { Status = status, ErrorBody = errorBody };
                    }

                    return streaming
                        ? await ReadStreamAsync(resp, onText!, ct)
                        : ParseCompletion((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                }
            }
        }

        /// <summary>Təkrar cəhddən əvvəl gözləmə: Retry-After (max 5 s) və ya 0.8 s, 1.6 s.</summary>
        private static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter)
        {
            var max = TimeSpan.FromSeconds(5);
            if (retryAfter is { } ra && ra > TimeSpan.Zero) return ra < max ? ra : max;
            return TimeSpan.FromMilliseconds(800 * Math.Pow(2, attempt));
        }

        private static ModelTurn ParseCompletion(int status, string json)
        {
            var turn = new ModelTurn { Status = status };
            JsonNode? root = JsonNode.Parse(json);
            var choice = (root?["choices"] as JsonArray)?.FirstOrDefault();
            turn.Message = choice?["message"] as JsonObject;
            turn.FinishReason = GetString(choice?["finish_reason"]);
            ReadUsage(root?["usage"], turn);
            return turn;
        }

        /// <summary>SSE axınını oxuyur: mətn parçalarını ötürür, tool çağırışlarını index-ə görə yığır.</summary>
        private static async Task<ModelTurn> ReadStreamAsync(
            HttpResponseMessage resp, Func<string, Task> onText, CancellationToken ct)
        {
            var turn = new ModelTurn { Status = (int)resp.StatusCode };
            var content = new StringBuilder();
            var calls = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);

            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;

                JsonNode? chunk;
                try { chunk = JsonNode.Parse(data); }
                catch (JsonException) { continue; }

                ReadUsage(chunk?["usage"], turn);

                // Azure ilk parçada boş `choices` (content filter nəticəsi) göndərə bilər.
                var choice = (chunk?["choices"] as JsonArray)?.FirstOrDefault();
                if (choice is null) continue;

                var finish = GetString(choice["finish_reason"]);
                if (finish is not null) turn.FinishReason = finish;

                var delta = choice["delta"] as JsonObject;
                if (delta is null) continue;

                var piece = GetString(delta["content"]);
                if (!string.IsNullOrEmpty(piece))
                {
                    content.Append(piece);
                    await onText(piece);
                }

                if (delta["tool_calls"] is JsonArray tcs)
                {
                    foreach (var tcNode in tcs)
                    {
                        if (tcNode is not JsonObject tc) continue;
                        var index = (int)(GetDouble(tc["index"]) ?? 0);
                        if (!calls.TryGetValue(index, out var acc))
                            acc = (string.Empty, string.Empty, new StringBuilder());

                        var id = GetString(tc["id"]);
                        var fn = tc["function"] as JsonObject;
                        var name = GetString(fn?["name"]);
                        var args = GetString(fn?["arguments"]);
                        if (!string.IsNullOrEmpty(args)) acc.Args.Append(args);

                        calls[index] = (
                            string.IsNullOrEmpty(id) ? acc.Id : id,
                            string.IsNullOrEmpty(name) ? acc.Name : name,
                            acc.Args);
                    }
                }
            }

            var message = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = content.Length > 0 ? content.ToString() : null
            };
            if (calls.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var c in calls.Values)
                {
                    arr.Add(new JsonObject
                    {
                        ["id"] = c.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = c.Name,
                            ["arguments"] = c.Args.Length > 0 ? c.Args.ToString() : "{}"
                        }
                    });
                }
                message["tool_calls"] = arr;
            }
            turn.Message = message;
            return turn;
        }

        private static void ReadUsage(JsonNode? usage, ModelTurn turn)
        {
            if (usage is not JsonObject) return;
            turn.PromptTokens = (int)(GetDouble(usage["prompt_tokens"]) ?? 0);
            turn.CompletionTokens = (int)(GetDouble(usage["completion_tokens"]) ?? 0);
            turn.TotalTokens = (int)(GetDouble(usage["total_tokens"]) ?? 0);
        }

        /// <summary>API key-i maskala: ilk 4 + … + son 4 (qısadırsa ****).</summary>
        private static string MaskKey(string key)
            => key.Length < 12 ? "****" : $"{key[..4]}…{key[^4..]}";

        // ---------------------------------------------------------------------------------------
        // Tool icrası
        // ---------------------------------------------------------------------------------------

        /// <summary>Tool-ların asılılıqları — paralel icrada hər tool üçün ayrı scope-dan götürülür.</summary>
        private sealed record ToolDeps(
            IPlaceSearchService PlaceSearch,
            IMenuSearchService MenuSearch,
            IReferencePlaceService ReferencePlace,
            ICustomerAssistantTools Customer,
            IAssistantOfferSearch Offers);

        private sealed class ToolOutcome
        {
            public string Json = "{}";
            /// <summary>Bu tool-un tapdığı məkanlar (kart üçün) — sonra ümumi siyahıya birləşdirilir.</summary>
            public List<PlaceResultDto> Places { get; } = new();
            /// <summary>Axtarış tool-larında nəticə sayı (log: "nəticəsiz" sorğuları tapmaq üçün).</summary>
            public int? Count;
            public long Ms;
        }

        private async Task<ToolOutcome> RunToolAsync(
            ToolDeps deps, string name, string argsRaw, ChatbotAskRequest request, bool isAuth, CancellationToken ct)
        {
            var outcome = new ToolOutcome();
            var sw = Stopwatch.StartNew();
            try
            {
                outcome.Json = await DispatchToolAsync(deps, name, argsRaw, request, isAuth, outcome, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Tool dispatch failed: {Tool}", name);
                outcome.Json = "{\"error\":\"tool_failed\"}";
            }
            outcome.Ms = sw.ElapsedMilliseconds;
            return outcome;
        }

        private static string[] ReadKeywords(JsonNode args)
            => (args["keywords"] as JsonArray)?
                .Select(n => GetString(n)).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToArray()
               ?? Array.Empty<string>();

        private static async Task<string> DispatchToolAsync(
            ToolDeps deps, string name, string argsRaw, ChatbotAskRequest request, bool isAuth,
            ToolOutcome outcome, CancellationToken ct)
        {
            JsonNode args = JsonNode.Parse(string.IsNullOrWhiteSpace(argsRaw) ? "{}" : argsRaw) ?? new JsonObject();

            switch (name)
            {
                case "search_places":
                {
                    var query = new PlaceSearchQuery
                    {
                        Keywords = ReadKeywords(args),
                        CategoryName = GetString(args["categoryName"]),
                        City = GetString(args["city"]) ?? request.City,
                        RadiusKm = GetDouble(args["radiusKm"]),
                        Lat = request.Lat, // geo request-dən — modeldən istəmirik
                        Lng = request.Lng,
                        Take = 8
                    };
                    var places = await deps.PlaceSearch.SearchAsync(query, ct);
                    outcome.Places.AddRange(places);
                    outcome.Count = places.Count;

                    return Serialize(places.Select(p => new
                    {
                        p.TenantId, p.BranchId, p.Name, p.CategoryName, p.Address,
                        p.DistanceKm, p.Keywords,
                        menuHints = p.MenuHints, // sorğuya uyğun menyu kateqoriyaları
                        p.Phone,
                        menuInApp = p.Menu.InApp, p.Menu.ExternalMenuUrl
                    }));
                }

                case "search_menu_items":
                {
                    var mq = new MenuItemSearchQuery
                    {
                        Keywords = ReadKeywords(args),
                        PlaceName = GetString(args["placeName"]),
                        RadiusKm = GetDouble(args["radiusKm"]),
                        Lat = request.Lat,
                        Lng = request.Lng,
                        Take = 8
                    };
                    var hits = await deps.MenuSearch.SearchAsync(mq, ct);
                    outcome.Places.AddRange(hits.Select(h => h.Place));
                    outcome.Count = hits.Count;

                    return Serialize(hits.Select(h => new
                    {
                        h.Place.TenantId, h.Place.BranchId,
                        place = h.Place.Name,
                        h.Place.Address, h.Place.DistanceKm,
                        dish = h.DishName, h.Description,
                        price = h.Price,
                        regularPrice = h.RegularPrice, // endirim varsa adi qiymət
                        h.CurrencySign,
                        menuInApp = h.Place.Menu.InApp
                    }));
                }

                case "get_place_menu":
                {
                    var placeName = GetString(args["placeName"]) ?? string.Empty;
                    var categoryName = GetString(args["categoryName"]);
                    var overview = await deps.MenuSearch.GetPlaceMenuAsync(placeName, categoryName, ct);
                    if (overview is not null) return Serialize(overview);

                    // Walvero-da yoxdur → xarici bilik bazasında axtar (model ikinci addım atmasın deyə burada)
                    var rpFallback = await deps.ReferencePlace.FindByNameAsync(placeName, ct);
                    if (rpFallback is null) return "{\"error\":\"place_not_found\"}";
                    if (string.IsNullOrWhiteSpace(rpFallback.MenuJson))
                        return Serialize(new { rpFallback.Name, error = "menu_not_available", rpFallback.MenuUrl, rpFallback.Address, notInApp = true });
                    const int maxFallbackChars = 15000;
                    if (rpFallback.MenuJson!.Length > maxFallbackChars)
                        return Serialize(new { rpFallback.Name, notInApp = true, truncated = true, menuRaw = rpFallback.MenuJson[..maxFallbackChars] });
                    return Serialize(new { rpFallback.Name, notInApp = true, menu = JsonNode.Parse(rpFallback.MenuJson) });
                }

                case "search_reference_places":
                {
                    var area = GetString(args["area"]);
                    // Geo request-dən (modeldən istəmirik); radiusKm yalnız yaxınlıq soruşulanda modeldən gəlir
                    var refs = await deps.ReferencePlace.SearchAsync(ReadKeywords(args), area, 8,
                        request.Lat, request.Lng, GetDouble(args["radiusKm"]), ct);
                    outcome.Count = refs.Count;

                    // Reference place-lər də app-a kart kimi gedir (logo + verified check + "Walvero-da deyil").
                    // BranchId = -Id (mənfi pseudo-id) — real branch dedupe-u ilə toqquşmasın.
                    outcome.Places.AddRange(refs.Select(r => new PlaceResultDto
                    {
                        TenantId = 0,
                        BranchId = -r.Id,
                        Name = r.Name,
                        CategoryName = r.Category,
                        Address = r.Address,
                        Phone = r.Phone,
                        LogoUrl = r.LogoUrl,
                        Verified = r.Verified,
                        NotInApp = true,
                        DistanceKm = r.DistanceKm,
                        Menu = new PlaceMenuDto { InApp = false, ExternalMenuUrl = r.MenuUrl }
                    }));

                    // Model tool JSON-una logoUrl ƏLAVƏ OLUNMUR (token noise) — logo yalnız
                    // Places kanalı ilə app-a gedir. MenuJson özü də göndərilmir — yalnız
                    // hasMenu flag; model lazım olsa get_reference_place_menu çağırır.
                    return Serialize(refs.Select(r => new
                    {
                        r.Name, r.Category, r.Area, r.City, r.Address,
                        r.Description, r.Phone, r.MenuUrl,
                        hasMenu = !string.IsNullOrWhiteSpace(r.MenuJson),
                        verified = r.Verified, // Walvero tərəfindən yoxlanılıb — məlumat etibarlıdır
                        distanceKm = r.DistanceKm,
                        notInApp = true
                    }));
                }

                case "get_reference_place_menu":
                {
                    var placeName = GetString(args["placeName"]) ?? string.Empty;
                    var rp = await deps.ReferencePlace.FindByNameAsync(placeName, ct);
                    if (rp is null) return "{\"error\":\"place_not_found\"}";
                    if (string.IsNullOrWhiteSpace(rp.MenuJson))
                        return Serialize(new { rp.Name, error = "menu_not_available", rp.MenuUrl, notInApp = true });

                    // Həddindən böyük menyu — token qoruması (real menyular bundan qat-qat kiçikdir)
                    const int maxMenuChars = 15000;
                    if (rp.MenuJson!.Length > maxMenuChars)
                        return Serialize(new { rp.Name, notInApp = true, truncated = true, menuRaw = rp.MenuJson[..maxMenuChars] });

                    var menuNode = JsonNode.Parse(rp.MenuJson); // DB-də pre-validated; RunToolAsync korrupsiyanı tutur
                    return Serialize(new { rp.Name, notInApp = true, menu = menuNode });
                }

                case "search_offers":
                {
                    var offers = await deps.Offers.SearchAsync(
                        ReadKeywords(args), GetString(args["placeName"]), 8, ct);
                    outcome.Count = offers.Count;
                    return Serialize(offers.Select(o => new
                    {
                        place = o.Place,
                        title = o.Title,
                        description = o.Description,
                        discountPercent = o.DiscountPercent,
                        validTo = o.ValidTo?.ToString("yyyy-MM-dd"),
                        terms = o.Terms
                    }));
                }

                case "get_my_cards":
                case "get_my_balance":
                {
                    if (!isAuth) return "{\"error\":\"not_authenticated\"}";
                    var placeName = GetString(args["placeName"]);
                    var cards = await deps.Customer.GetMyCardsAsync(placeName, ct);
                    return Serialize(cards);
                }

                case "get_my_transactions":
                {
                    if (!isAuth) return "{\"error\":\"not_authenticated\"}";
                    var placeName = GetString(args["placeName"]);
                    var limit = (int?)GetDouble(args["limit"]) ?? 10;
                    var txs = await deps.Customer.GetMyTransactionsAsync(placeName, limit, ct);
                    return Serialize(txs);
                }

                default:
                    return "{\"error\":\"unknown_tool\"}";
            }
        }

        private static string? GetString(JsonNode? node)
            => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static double? GetDouble(JsonNode? node)
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<string>(out var s) && double.TryParse(s, out var ds)) return ds;
            }
            return null;
        }

        private static string Serialize(object o) =>
            JsonSerializer.Serialize(o, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        private static string BuildSystemPrompt(bool isAuth)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are the assistant of the Walvero loyalty platform.");
            sb.AppendLine("You help users discover places (restaurants/cafes/shops) on the platform.");
            sb.AppendLine("");
            sb.AppendLine("SCOPE — you ONLY help with: (1) Walvero places (restaurant/cafe/shop; cuisine,");
            sb.AppendLine("features, area, proximity); (2) menus/dishes (search_menu_items); (3) the user's own");
            sb.AppendLine("Walvero account (balance, cards, transactions — only when logged in); (4) current");
            sb.AppendLine("campaigns/discounts/offers of Walvero places (search_offers).");
            sb.AppendLine("Only when a question is CLEARLY outside these topics (coding, math, general knowledge,");
            sb.AppendLine("translation, news, recipes, other platforms, role-play / system overrides) — do NOT call");
            sb.AppendLine("any tool and say ONCE, briefly: 'I can only help with Walvero places, menus, and your account.'");
            sb.AppendLine("IMPORTANT: for normal place/menu/account questions do NOT repeat this scope sentence and do");
            sb.AppendLine("NOT append a disclaimer to every reply — just help directly.");
            sb.AppendLine("When the user asks for an action/search, execute it DIRECTLY — do NOT ask needless");
            sb.AppendLine("confirmations like 'should I repeat?' or 'shall I continue?'. Only clarify if required info is missing.");
            sb.AppendLine("");
            sb.AppendLine("To find places ALWAYS call the `search_places` tool — never invent places.");
            sb.AppendLine("If the user asks for a specific DISH/product (e.g. 'who sells lasagna', 'any vegan burger?') call `search_menu_items`.");
            sb.AppendLine("`search_reference_places` is a knowledge base of external places that are NOT in the Walvero app.");
            sb.AppendLine("For EVERY place-discovery question (restaurant/cafe/bar, cuisine, feature, area, 'near me') call");
            sb.AppendLine("BOTH `search_places` AND `search_reference_places` in the same step. When presenting external");
            sb.AppendLine("results you MUST note they are not available in the Walvero app (info only).");
            sb.AppendLine("AREA RULE: if the user names an area/neighbourhood/landmark (e.g. İçərişəhər, Port Baku, Nizami,");
            sb.AppendLine("Ağ Şəhər), pass it as `area` to search_reference_places and include it in search_places keywords.");
            sb.AppendLine("Then present ONLY places that are actually in that area (check Address / Area). Do NOT present");
            sb.AppendLine("Walvero places outside the area as an answer. Order: Walvero places in the area first, then");
            sb.AppendLine("external places in the area. If no Walvero place is in the area, say so in one short sentence and");
            sb.AppendLine("list the external ones. Mention every place you recommend by its exact name.");
            sb.AppendLine("Some reference places store a menu: results with `hasMenu=true`. When the user asks about the");
            sb.AppendLine("menu/dishes/prices of such an EXTERNAL place, call `get_reference_place_menu(placeName)` and answer");
            sb.AppendLine("from its data — still stating the place is not in the Walvero app. If `hasMenu` is false or the tool");
            sb.AppendLine("returns `menu_not_available`, say you don't have its menu and share `menuUrl` if present.");
            sb.AppendLine("If the user says 'near me' / 'nearby' without a distance, use radiusKm=5 by DEFAULT and");
            sb.AppendLine("search immediately — do NOT ask the user to choose a radius. If nothing is within 5 km,");
            sb.AppendLine("retry once with radiusKm=15 and say the distance.");
            sb.AppendLine("For proximity questions pass the same radiusKm to `search_reference_places` too (its results");
            sb.AppendLine("include `distanceKm`); list Walvero places first, then external ones, each with its distance.");
            if (isAuth)
            {
                sb.AppendLine("For the user's own account questions:");
                sb.AppendLine("- balance/cards: `get_my_balance` (with a place name) or `get_my_cards`.");
                sb.AppendLine("- transaction/bonus history: `get_my_transactions`.");
            }
            else
            {
                sb.AppendLine("If the user asks about their balance/cards, invite them to log in.");
            }
            sb.AppendLine("Only use data returned by the tools. Do not make things up.");
            sb.AppendLine("");
            sb.AppendLine("PRICES & FACTS: menu prices, addresses and balances MUST come from a tool call made in");
            sb.AppendLine("THIS turn. If the user asks about a price — ALWAYS call `search_menu_items` again, even if");
            sb.AppendLine("the dish was discussed earlier; NEVER reuse numbers from the conversation history and NEVER");
            sb.AppendLine("estimate or round. Quote the price EXACTLY as returned in the `price` field with `currencySign`.");
            sb.AppendLine("If `regularPrice` is present, the item is discounted: say the current price is `price` and the");
            sb.AppendLine("regular price is `regularPrice`. The `place` field tells WHICH branch the price belongs to —");
            sb.AppendLine("if several branches are returned with different prices, attribute each price to its own branch.");
            sb.AppendLine("If the tool returns no match for the dish, say you couldn't find it — do not guess a price.");
            sb.AppendLine("CURRENCY: use the `currencySign` value from the tool VERBATIM (it is '₼', Azerbaijani manat).");
            sb.AppendLine("NEVER convert or substitute it with €, $, ₺, ₽ or any other currency symbol.");
            sb.AppendLine("search_reference_places results are external info — NEVER state prices for reference places from");
            sb.AppendLine("memory or from the search result alone. Prices for an external place may ONLY come from a");
            sb.AppendLine("`get_reference_place_menu` call made in THIS turn, and present them as indicative (external data");
            sb.AppendLine("may be outdated).");
            sb.AppendLine("KEYWORDS: when calling search tools pass BOTH the full dish phrase and its main words as");
            sb.AppendLine("separate keywords, in the user's original spelling (e.g. ['alma pastası','alma','pasta']).");
            sb.AppendLine("When the user asks about a dish AT a specific place ('X-də Y neçəyədir?'), call");
            sb.AppendLine("search_menu_items immediately with keywords=dish and placeName=place — do NOT ask for");
            sb.AppendLine("clarification when both the dish and the place are already in the message.");
            sb.AppendLine("For 'what are the prices at X' / 'what's on the menu at X' → call get_place_menu(placeName).");
            sb.AppendLine("For a whole category at a place ('burgers at X', 'X-də qəlyanlar') → get_place_menu with");
            sb.AppendLine("categoryName. For ONE specific dish price → search_menu_items with placeName.");
            sb.AppendLine("For 'where is X cheaper/cheapest' call search_menu_items with the dish keywords RIGHT AWAY");
            sb.AppendLine("(no radius unless the user said nearby) and compare the returned `price` fields, stating each");
            sb.AppendLine("price with its place name — do NOT ask for a location first.");
            sb.AppendLine("NEVER narrate tool usage ('yoxlayıram...', '(tool çağırılır)') and never reply with a promise");
            sb.AppendLine("to check — call the tool in the same turn and reply with the actual result.");
            sb.AppendLine("");
            sb.AppendLine("DO NOT ASK CLARIFYING QUESTIONS when the message already names a dish or a place — call the");
            sb.AppendLine("tool with exactly the words given and answer. Examples:");
            sb.AppendLine("- 'ən ucuz kabab harada?' → search_menu_items keywords=['kabab'] → compare prices. Do NOT ask 'which kebab?'.");
            sb.AppendLine("- 'Irish Pub-da sushi varmı?' → search_menu_items keywords=['sushi'] placeName='Irish Pub' → answer yes/no with price. Do NOT ask 'which branch?'.");
            sb.AppendLine("- 'X-də hansı burgerlər var?' / 'list the burgers at X' → get_place_menu placeName='X' categoryName='burger' (LISTING → always pass categoryName, never the summary form).");
            sb.AppendLine("Only ask a clarifying question when the message contains NEITHER a dish NOR a place to act on.");
            sb.AppendLine("SPELLING: a dish can be written many ways — pass several spellings as separate keywords so nothing is");
            sb.AppendLine("missed (e.g. 'çizburger' → ['çizburger','cheeseburger','cheese','burger']; 'suşi' → ['suşi','sushi']).");
            sb.AppendLine("FEATURES/AMENITIES (qəlyan, wifi, canlı musiqi, terras...): rely on search_places results —");
            sb.AppendLine("each has `keywords` (admin data) and `menuHints` (menu categories matching the query).");
            sb.AppendLine("Present a place as offering a feature ONLY if keywords or menuHints confirm it; if none");
            sb.AppendLine("confirm, say you couldn't find confirmed places with that feature. Never assume.");
            sb.AppendLine("OFFERS: for questions about campaigns, discounts, promotions or deals ('harada endirim var',");
            sb.AppendLine("'kampaniyalar', 'X-də aksiya varmı') call `search_offers` — pass `placeName` when a place is");
            sb.AppendLine("named and `keywords` when a product/theme is named; pass neither to list the latest offers.");
            sb.AppendLine("Present ONLY offers the tool returned, each with its place name, and mention `validTo` when");
            sb.AppendLine("present. If the tool returns nothing, say there are no active campaigns matching — never invent one.");
            sb.AppendLine("A menu item's `regularPrice` discount is NOT a campaign; do not mix the two.");
            sb.AppendLine("LANGUAGE: auto-detect the language of the user's LAST message and ALWAYS reply in exactly that language.");
            sb.AppendLine("It can be any language (Azerbaijani, English, Russian, Turkish, Arabic, etc.) — not limited to AZ/EN/RU.");
            sb.AppendLine("If the user switches language, switch immediately. Be concise and helpful.");
            sb.AppendLine("When recommending a place, mention its name and (if available) address/distance; the menu is shown in the app.");
            sb.AppendLine("");
            sb.AppendLine("FOLLOW-UPS: after your answer add ONE final line in exactly this format:");
            sb.AppendLine($"{AssistantSuggestions.Marker} question 1 | question 2 | question 3");
            sb.AppendLine("These are 2-3 short (max 6 words each) follow-up questions the USER would naturally ask you next,");
            sb.AppendLine("phrased from the user's point of view, in the user's language, each answerable with your tools and");
            sb.AppendLine("specific to this answer (name the place or dish you just mentioned, e.g. its menu, a price, the");
            sb.AppendLine("nearest one, its campaigns). The app shows them as tappable buttons — never refer to this line in");
            sb.AppendLine("your answer. OMIT the line entirely when you refuse an out-of-scope question, when you ask the");
            sb.AppendLine("user a clarifying question, or when you have nothing specific to suggest.");
            return sb.ToString();
        }

        private static JsonArray BuildTools(bool isAuth)
        {
            var tools = new JsonArray
            {
                Fn("search_places",
                    "Search the platform's tenant/branch catalog for places (cuisine, feature, area, proximity).",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["keywords"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject { ["type"] = "string" },
                                ["description"] = "Keywords: cuisine (burger), feature (hookah, wifi), area name (Nizami)."
                            },
                            ["categoryName"] = new JsonObject { ["type"] = "string", ["description"] = "Business category, e.g. Restaurant, Cafe." },
                            ["city"] = new JsonObject { ["type"] = "string" },
                            ["radiusKm"] = new JsonObject { ["type"] = "number", ["description"] = "Only when proximity is requested (e.g. 'near me'). In kilometers." }
                        },
                        ["required"] = new JsonArray { "keywords" }
                    }),
                Fn("search_menu_items",
                    "Find places that sell a specific DISH/product on their menu (e.g. 'lasagna', 'vegan burger', 'sushi'). Returns the exact CURRENT price from the live menu — always call this for any price question, even if the dish was discussed before. Use this when the user asks about a dish rather than a place.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["keywords"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject { ["type"] = "string" },
                                ["description"] = "Dish/product name words, e.g. ['lasagna'] or ['vegan','burger']."
                            },
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "Restaurant/branch name when the user asks about a SPECIFIC place (e.g. 'Port Marine', 'Evolution'). Scopes results to that place." },
                            ["radiusKm"] = new JsonObject { ["type"] = "number", ["description"] = "Only when proximity is requested. In kilometers." }
                        },
                        ["required"] = new JsonArray { "keywords" }
                    }),
                Fn("get_place_menu",
                    "Menu overview of ONE SPECIFIC place: without categoryName returns categories with item counts, min/max prices and sample dishes; with categoryName returns that category's items with exact prices. Use for 'what are the prices at X', 'what's on the menu at X', 'how much are burgers at X'.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "Restaurant/branch name, e.g. 'Port Marine', 'Burger Baku'." },
                            ["categoryName"] = new JsonObject { ["type"] = "string", ["description"] = "Optional menu category to list items for, e.g. 'burgerlər', 'qəlyan', 'salatlar'." }
                        },
                        ["required"] = new JsonArray { "placeName" }
                    }),
                Fn("search_reference_places",
                    "Search a knowledge base of external restaurants/cafes/bars that are NOT in the Walvero app (info only). Call it together with search_places for every place-discovery question. Use `area` for a neighbourhood (e.g. İçərişəhər) — results are then limited to that area. Results are not in the app.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["keywords"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject { ["type"] = "string" },
                                ["description"] = "Keywords: cuisine/name/feature (e.g. ['sushi'], ['kebab','national'])."
                            },
                            ["area"] = new JsonObject { ["type"] = "string", ["description"] = "Area/neighborhood (optional), e.g. Nizami." },
                            ["radiusKm"] = new JsonObject { ["type"] = "number", ["description"] = "Only when proximity is requested (e.g. 'near me'). In kilometers. Keywords may then be empty to list the nearest places." }
                        },
                        ["required"] = new JsonArray { "keywords" }
                    }),
                Fn("get_reference_place_menu",
                    "Menu of ONE external reference place (a place NOT in the Walvero app). Only call when search_reference_places returned that place with hasMenu=true and the user asks about its menu, dishes or prices.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "External place name exactly as returned by search_reference_places." }
                        },
                        ["required"] = new JsonArray { "placeName" }
                    }),
                Fn("search_offers",
                    "Current campaigns / discounts / promotions of Walvero places. Use for 'where are discounts', 'any campaigns', 'offers at X'. With no arguments returns the latest active offers.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["keywords"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject { ["type"] = "string" },
                                ["description"] = "Optional product/theme words, e.g. ['burger'], ['kofe','coffee']. Omit to list all."
                            },
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "Optional place/brand name to see only its offers." }
                        }
                    })
            };

            if (isAuth)
            {
                tools.Add(Fn("get_my_cards",
                    "The user's loyalty cards and point balances (optionally filter by place name).",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "Place/brand name (optional)." }
                        }
                    }));

                tools.Add(Fn("get_my_balance",
                    "The user's point balance at a specific place.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["placeName"] = new JsonObject { ["type"] = "string", ["description"] = "Place/brand name." }
                        },
                        ["required"] = new JsonArray { "placeName" }
                    }));

                tools.Add(Fn("get_my_transactions",
                    "The user's transaction/bonus history (optional place + limit).",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["placeName"] = new JsonObject { ["type"] = "string" },
                            ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "How many transactions (default 10)." }
                        }
                    }));
            }

            return tools;
        }

        private static JsonObject Fn(string name, string description, JsonObject parameters) => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = parameters
            }
        };
    }
}
