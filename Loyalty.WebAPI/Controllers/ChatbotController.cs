using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Helpers;
using Loyalty.Business.Results;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.Business.Services.Implementations.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.WebAPI.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class ChatbotController : ControllerBase
    {
        private readonly IPlaceAssistantService _assistant;
        private readonly IPlaceSearchService _placeSearch;
        private readonly IKeywordGenerationService _keywordGen;
        private readonly ITenantProvider _tenantProvider;
        private readonly IMemoryCache _cache;
        private readonly IChatbotLogService _chatLog;
        private readonly IConfiguration _config;
        private readonly BlobUrlRewriter _blobUrls;

        // Yüngül rate-limit: eyni istifadəçi/IP-dən dəqiqədə N sorğu (spam + LLM xərci qoruması).
        // 20 real söhbətdə tez bitirdi ("limit bitib") — 60-a qaldırıldı.
        private const int MaxPerMinute = 60;

        // Günlük büdcə (UTC günü). Config ilə dəyişir: Chatbot:DailyLimitAuth / Chatbot:DailyLimitAnon (0 = limitsiz).
        // Anonim limit IP-yədir və eyni IP-ni bir neçə nəfər paylaşa bilər (ofis, mobil operator NAT).
        private const int DefaultDailyAuth = 1000;
        private const int DefaultDailyAnon = 300;

        private static readonly JsonSerializerOptions SseJson = new(JsonSerializerDefaults.Web);

        public ChatbotController(
            IPlaceAssistantService assistant,
            IPlaceSearchService placeSearch,
            IKeywordGenerationService keywordGen,
            ITenantProvider tenantProvider,
            IMemoryCache cache,
            IChatbotLogService chatLog,
            IConfiguration config,
            BlobUrlRewriter blobUrls)
        {
            _assistant = assistant;
            _placeSearch = placeSearch;
            _keywordGen = keywordGen;
            _tenantProvider = tenantProvider;
            _cache = cache;
            _chatLog = chatLog;
            _config = config;
            _blobUrls = blobUrls;
        }

        /// <summary>Super-admin: tenant üçün AI ilə açar sözləri generasiya et (redaktəyə təklif).</summary>
        [HttpPost]
        [Authorize(
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
            Policy = "SuperAdminOnly")]
        public async Task<IActionResult> GenerateKeywords([FromQuery] int tenantId, CancellationToken ct)
        {
            var result = await _keywordGen.GenerateForTenantAsync(tenantId, ct);
            if (!result.Success)
                return BadRequest(result);
            return Ok(result);
        }

        /// <summary>
        /// Super-admin AI səhifəsi — keyword-lərin necə işlədiyini test et (LLM-siz, birbaşa
        /// PlaceSearchService). Azure OpenAI qoşulmasa belə işləyir.
        /// </summary>
        [HttpGet]
        [Authorize(
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
            Policy = "SuperAdminOnly")]
        public async Task<IActionResult> TestSearch(
            [FromQuery] string q,
            [FromQuery] double? lat,
            [FromQuery] double? lng,
            [FromQuery] double? radiusKm,
            CancellationToken ct)
        {
            var keywords = (q ?? string.Empty)
                .Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);

            var query = new Loyalty.Business.Dtos.Chatbot.PlaceSearchQuery
            {
                Keywords = keywords,
                Lat = lat,
                Lng = lng,
                RadiusKm = radiusKm,
                Take = 12
            };

            var places = await _placeSearch.SearchAsync(query, ct);
            return Ok(new ServiceResult(true, places));
        }

        /// <summary>
        /// Chatbot sorğusu. Anonim (məkan-kəşf) və ya JWT-li (şəxsi hesab) işləyir.
        /// JWT gələrsə şəxsi tool-lar avtomatik aktivləşir.
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> Ask([FromBody] ChatbotAskRequest request, CancellationToken ct)
        {
            var refusal = Gate(request);
            if (refusal is not null)
                return Ok(ServiceResult<AssistantReply>.Fail(refusal));

            var reply = await _assistant.AskAsync(request, ct);
            return Ok(ServiceResult<AssistantReply>.Ok(reply));
        }

        /// <summary>
        /// <see cref="Ask"/>-ın streaming variantı (Server-Sent Events). Hadisələr:
        /// `status` {kind} — tool işləyir; `delta` {text} — cavabın növbəti parçası; `reset` — göstərilən mətni sil;
        /// `done` — yekun <see cref="AssistantReply"/>; `error` {message} — sorğu qəbul edilmədi.
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        public async Task AskStream([FromBody] ChatbotAskRequest request, CancellationToken ct)
        {
            // Qeyd: BlobUrlRewriteMiddleware `Accept: text/event-stream` sorğularını buferləmir —
            // app bu header-i göndərir. Header-siz çağırışda (CDN açıqdırsa) cavab sonda birdəfəyə çatar.
            Response.ContentType = "text/event-stream";
            Response.Headers["Cache-Control"] = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            try
            {
                var refusal = Gate(request);
                if (refusal is not null)
                {
                    await WriteEventAsync("error", new { message = refusal }, ct);
                    return;
                }

                var reply = await _assistant.AskStreamAsync(request, ev => WriteEventAsync(ev.Type, ev, ct), ct);
                await WriteEventAsync("done", reply, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // İstifadəçi ekranı bağladı — yazacaq yer yoxdur.
            }
        }

        private async Task WriteEventAsync(string name, object payload, CancellationToken ct)
        {
            // Real tip ilə serializə olunur ki, bütün sahələr yazılsın (object kimi yox).
            // Logo URL-ləri: adi JSON cavablarında bunu middleware edir, axında özümüz edirik.
            var json = _blobUrls.RewriteAll(JsonSerializer.Serialize(payload, payload.GetType(), SseJson));
            await Response.WriteAsync($"event: {name}\ndata: {json}\n\n", ct);
            await Response.Body.FlushAsync(ct);
        }

        /// <summary>Cavaba rəy (👍/👎). LogId cavabla birgə gəlir; təxmin edilə bilməyən Guid-dir.</summary>
        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> Feedback([FromBody] ChatbotFeedbackRequest request, CancellationToken ct)
        {
            if (request is null || request.LogId == Guid.Empty)
                return Ok(ServiceResult<bool>.Fail("Cavab tapılmadı."));

            var ok = await _chatLog.SetFeedbackAsync(request.LogId, request.Value, ct);
            return Ok(ok ? ServiceResult<bool>.Ok(true) : ServiceResult<bool>.Fail("Cavab tapılmadı."));
        }

        /// <summary>Super-admin: köməkçi sorğularının siyahısı (kind: all | error | noresult | up | down).</summary>
        [HttpGet]
        [Authorize(
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
            Policy = "SuperAdminOnly")]
        public async Task<IActionResult> Logs([FromQuery] ChatLogFilter filter, CancellationToken ct)
        {
            var page = await _chatLog.GetPagedAsync(filter ?? new ChatLogFilter(), ct);
            return Ok(ServiceResult<ChatLogPageDto>.Ok(page));
        }

        /// <summary>Super-admin: son N günün icmalı (say, xəta, nəticəsiz, rəylər, token, gün üzrə).</summary>
        [HttpGet]
        [Authorize(
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
            Policy = "SuperAdminOnly")]
        public async Task<IActionResult> LogStats([FromQuery] int days = 7, CancellationToken ct = default)
        {
            var stats = await _chatLog.GetStatsAsync(days, ct);
            return Ok(ServiceResult<ChatLogStatsDto>.Ok(stats));
        }

        /// <summary>
        /// Super-admin AI simulyatoru: sual real pipeline-dan keçir, bütün mərhələlərin
        /// trace-i qaytarılır (prompt, tool schemas, model raw cavabları, tool nəticələri, token/ms).
        /// </summary>
        [HttpPost]
        [Authorize(
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
            Policy = "SuperAdminOnly")]
        public async Task<IActionResult> Simulate([FromBody] ChatbotSimulateRequest request, CancellationToken ct)
        {
            if (request?.Messages is null || request.Messages.Count == 0)
                return Ok(ServiceResult<ChatbotSimulationResult>.Fail("Mesaj boşdur."));

            var result = await _assistant.SimulateAsync(request, ct);
            return Ok(ServiceResult<ChatbotSimulationResult>.Ok(result));
        }

        /// <summary>Sorğunu təmizləyir və limitləri yoxlayır. Rədd edilərsə istifadəçiyə göstəriləcək mətn.</summary>
        private string? Gate(ChatbotAskRequest request)
        {
            var invalid = ChatbotRequestGuard.Sanitize(request);
            if (invalid is not null) return invalid;

            var userId = _tenantProvider.CurrentUserId;
            bool isUser = !string.IsNullOrWhiteSpace(userId);
            var identity = isUser
                ? $"u:{userId}"
                : $"ip:{ChatbotRequestGuard.ClientIp(Request.Headers["X-Forwarded-For"].ToString(), HttpContext.Connection.RemoteIpAddress?.ToString()) ?? "anon"}";

            if (!TryConsume($"chatbot:rl:{identity}", MaxPerMinute, TimeSpan.FromMinutes(1)))
                return "Çox sayda sorğu göndərildi, bir azdan yenidən cəhd edin.";

            var daily = isUser
                ? _config.GetValue("Chatbot:DailyLimitAuth", DefaultDailyAuth)
                : _config.GetValue("Chatbot:DailyLimitAnon", DefaultDailyAnon);
            var today = DateTime.UtcNow.ToString("yyyyMMdd");
            if (daily > 0 && !TryConsume($"chatbot:day:{today}:{identity}", daily, TimeSpan.FromHours(24)))
                return "Bu günlük sual limitinə çatdınız, sabah yenidən cəhd edin.";

            return null;
        }

        private sealed class Counter { public int Value; }

        /// <summary>
        /// Sabit pəncərəli sayğac. Müddət yalnız pəncərə yarananda qoyulur — əvvəlki versiya hər sorğuda
        /// müddəti yeniləyirdi, ona görə fasiləsiz yazan istifadəçinin sayğacı heç vaxt sıfırlanmırdı.
        /// </summary>
        private bool TryConsume(string key, int limit, TimeSpan window)
        {
            var counter = _cache.GetOrCreate(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = window;
                return new Counter();
            })!;
            return Interlocked.Increment(ref counter.Value) <= limit;
        }
    }
}
