using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loyalty.Business.Services.Abstractions.Main;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Loyalty.Business.Services.Implementations.Main
{
    public class IikoPosApiClient : IIikoPosApiClient
    {
        private const string BaseUrl = "https://api-ru.iiko.services";
        private static readonly TimeSpan TokenCacheDuration = TimeSpan.FromMinutes(55);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;
        private readonly ILogger<IikoPosApiClient> _logger;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // iiko bəzi cavablarda PascalCase açar qaytarır ("Programs" — withoutMarketingCampaigns=false) → oxuma case-insensitive
            PropertyNameCaseInsensitive = true
        };

        public IikoPosApiClient(
            IHttpClientFactory httpClientFactory,
            IMemoryCache cache,
            ILogger<IikoPosApiClient> logger)
        {
            _httpClientFactory = httpClientFactory;
            _cache = cache;
            _logger = logger;
        }

        public async Task<string?> GetAccessTokenAsync(string apiLogin, string? appId = null, string? clientSecret = null, CancellationToken ct = default)
        {
            var cacheKey = $"iiko_token_{apiLogin}_{appId}";
            if (_cache.TryGetValue(cacheKey, out string? cachedToken))
                return cachedToken;

            // iiko auth v2 — body {apiLogin, appId?, clientSecret?} → {correlationId, token}.
            // appId/clientSecret backward-compat üçün optional — boşdursa göndərilmir.
            // Dictionary istifadə olunur (camelCase policy dict açarlarına şamil olunmur → açarlar düz gedir).
            var body = new Dictionary<string, string> { ["apiLogin"] = apiLogin };
            if (!string.IsNullOrWhiteSpace(appId)) body["appId"] = appId;
            if (!string.IsNullOrWhiteSpace(clientSecret)) body["clientSecret"] = clientSecret;

            var response = await PostAsync<IikoTokenResponse>(
                null, "/api/v2/access_token", body, ct);

            if (response?.Token == null)
                return null;

            _cache.Set(cacheKey, response.Token, TokenCacheDuration);
            return response.Token;
        }

        public async Task<IikoCustomerResponse?> CreateOrUpdateCustomerAsync(
            string accessToken, Guid organizationId, IikoCustomerDto customer, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                id = customer.Id,
                name = customer.Name,
                surName = customer.Surname,
                phone = customer.Phone,
                email = customer.Email,
                cardTrack = customer.CardTrack,
                cardNumber = customer.CardNumber,
                birthday = customer.Birthday
            };

            return await PostAsync<IikoCustomerResponse>(
                accessToken, "/api/1/loyalty/iiko/customer/create_or_update", payload, ct);
        }

        public async Task<IikoCustomerInfoResponse?> GetCustomerInfoAsync(
            string accessToken, Guid organizationId, string? phone = null, string? cardTrack = null, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                type = phone != null ? "phone" : "cardTrack",
                phone,
                cardTrack
            };

            return await PostAsync<IikoCustomerInfoResponse>(
                accessToken, "/api/1/loyalty/iiko/customer/info", payload, ct);
        }

        public async Task<bool> AddCustomerCardAsync(
            string accessToken, Guid organizationId, Guid customerId, string cardTrack, string cardNumber, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                customerId,
                cardTrack,
                cardNumber
            };

            var result = await PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer/card/add", payload, ct);
            return result;
        }

        public async Task<bool> AddCustomerToProgramAsync(
            string accessToken, Guid organizationId, Guid customerId, Guid programId, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                customerId,
                programId
            };

            return await PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer/program/add", payload, ct);
        }

        public async Task<bool> TopUpWalletAsync(
            string accessToken, Guid organizationId, Guid customerId, Guid walletId, decimal amount, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                customerId,
                walletId,
                sum = amount
            };

            return await PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer/wallet/topup", payload, ct);
        }

        public async Task<bool> ChargeOffWalletAsync(
            string accessToken, Guid organizationId, Guid customerId, Guid walletId, decimal amount, CancellationToken ct = default)
        {
            var payload = new
            {
                organizationId,
                customerId,
                walletId,
                sum = amount
            };

            return await PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer/wallet/chargeoff", payload, ct);
        }

        public async Task<IikoApiResult<IikoCustomerInfoResponse>> FindCustomerAsync(
            string accessToken, Guid organizationId, IikoCustomerLookup lookup, string value, CancellationToken ct = default)
        {
            var type = lookup switch
            {
                IikoCustomerLookup.Id => "id",
                IikoCustomerLookup.Phone => "phone",
                IikoCustomerLookup.CardNumber => "cardNumber",
                IikoCustomerLookup.Email => "email",
                _ => "cardTrack"
            };

            // Dictionary: camelCase policy dict açarlarına şamil olunmur, dəyər sahəsinin adı type ilə eynidir.
            var payload = new Dictionary<string, object>
            {
                ["organizationId"] = organizationId,
                ["type"] = type,
                [type] = value
            };

            return await PostWithStatusAsync<IikoCustomerInfoResponse>(accessToken, "/api/1/loyalty/iiko/customer/info", payload, ct);
        }

        public async Task<IikoOrganization[]?> GetOrganizationsAsync(string accessToken, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoOrganizationsResponse>(
                accessToken, "/api/1/organizations", new { }, ct);

            return response?.Organizations;
        }

        public async Task<List<IikoTerminalGroupBlock>?> GetTerminalGroupsAsync(
            string accessToken, IEnumerable<Guid> organizationIds, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoTerminalGroupsResponse>(
                accessToken, "/api/1/terminal_groups", new { organizationIds = organizationIds.ToArray() }, ct);

            return response?.TerminalGroups;
        }

        public async Task<List<IikoLoyaltyProgram>?> GetLoyaltyProgramsAsync(
            string accessToken, Guid organizationId, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoLoyaltyProgramsResponse>(
                accessToken, "/api/1/loyalty/iiko/program", new { organizationId }, ct);

            // Ümumi "returned BadRequest" logunda org id yoxdur — "Transport_WrongCrmId / Organization N not found"
            // (org iikoCard-a bağlı deyil) hallarında hansı org olduğunu görmək üçün.
            if (response == null)
                _logger.LogWarning("iiko loyalty programs unavailable for organizationId={OrgId}", organizationId);

            return response?.Programs;
        }

        public async Task<List<IikoLoyaltyProgramDetail>?> GetLoyaltyProgramsDetailedAsync(
            string accessToken, Guid organizationId, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoLoyaltyProgramsDetailedResponse>(
                accessToken, "/api/1/loyalty/iiko/program", new { organizationId, withoutMarketingCampaigns = false }, ct);
            if (response == null)
                _logger.LogWarning("iiko loyalty programs (detailed) unavailable for organizationId={OrgId}", organizationId);
            return response?.Programs;
        }

        private const int NomenclaturePageSize = 1000;   // iiko limiti: 1..1000
        private const int NomenclatureMaxPages = 50;

        /// <summary>
        /// `/api/1/nomenclature` iiko tərəfindən bağlanıb (410 Gone, 2026-11). Yeni nomenklatura API-si:
        /// v2/product/list + v2/group/list + v1/category/list (səhifələnir, apiLogin səviyyəsində — organizationId qəbul etmir).
        /// Cavab köhnə <see cref="IikoNomenclatureResponse"/> formatına çevrilir ki, çağıranlar dəyişməsin.
        /// </summary>
        public async Task<IikoNomenclatureResponse?> GetNomenclatureAsync(
            string accessToken, Guid organizationId, CancellationToken ct = default)
        {
            var products = new List<IikoProduct>();
            for (var page = 0; page < NomenclatureMaxPages; page++)
            {
                var r = await PostAsync<NomenclatureV2ProductPage>(accessToken, "/api/nomenclature/v2/product/list",
                    new { limit = NomenclaturePageSize, offset = page * NomenclaturePageSize }, ct);
                if (r == null)
                {
                    _logger.LogWarning("iiko nomenclature v2 products unavailable. organizationId={OrgId}, page={Page}", organizationId, page);
                    if (page == 0) return null;
                    break;
                }
                var items = r.Items ?? new();
                products.AddRange(items.Where(p => p.ProductId != Guid.Empty).Select(p => new IikoProduct
                {
                    Id = p.ProductId,
                    Name = p.Name,
                    // Köhnə nomenklaturanın "code"-u = artikul (num) — plugin ProductNumber ilə eyni ("00571")
                    Code = !string.IsNullOrWhiteSpace(p.ProductArticle) ? p.ProductArticle : p.Code,
                    ParentGroup = p.ParentGroupId,
                    GroupId = p.ParentGroupId,
                    ProductCategoryId = p.CategoryId,
                    Type = p.Type,
                    IsDeleted = p.IsDeleted
                }));
                if (items.Count < NomenclaturePageSize || (r.TotalCount is { } total && products.Count >= total)) break;
            }

            var groups = new List<IikoProductGroup>();
            for (var page = 0; page < NomenclatureMaxPages; page++)
            {
                var r = await PostAsync<NomenclatureV2GroupPage>(accessToken, "/api/nomenclature/v2/group/list",
                    new { limit = NomenclaturePageSize, offset = page * NomenclaturePageSize }, ct);
                var items = r?.Groups ?? new();
                groups.AddRange(items.Where(g => g.GroupId != Guid.Empty).Select(g => new IikoProductGroup
                {
                    Id = g.GroupId,
                    Name = g.Name,
                    ParentGroup = g.ParentId,
                    IsDeleted = g.IsDeleted
                }));
                if (r == null || items.Count < NomenclaturePageSize) break;
            }

            var categories = new List<IikoProductCategory>();
            for (var page = 0; page < NomenclatureMaxPages; page++)
            {
                var r = await PostAsync<NomenclatureV1CategoryPage>(accessToken, "/api/nomenclature/v1/category/list",
                    new { includeDeleted = true, limit = NomenclaturePageSize, offset = page * NomenclaturePageSize }, ct);
                var items = r?.Items ?? new();
                categories.AddRange(items.Where(c => c.Id != Guid.Empty).Select(c => new IikoProductCategory
                {
                    Id = c.Id,
                    Name = c.Name,
                    IsDeleted = c.IsDeleted
                }));
                if (r == null || items.Count < NomenclaturePageSize || (r.TotalCount is { } total && categories.Count >= total)) break;
            }

            _logger.LogInformation("iiko nomenclature v2 loaded. organizationId={OrgId}, products={Products}, groups={Groups}, categories={Categories}",
                organizationId, products.Count, groups.Count, categories.Count);
            return new IikoNomenclatureResponse { Products = products, Groups = groups, ProductCategories = categories };
        }

        public async Task<List<IikoGuestCategory>?> GetGuestCategoriesAsync(
            string accessToken, Guid organizationId, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoGuestCategoriesResponse>(
                accessToken, "/api/1/loyalty/iiko/customer_category", new { organizationId }, ct);
            if (response == null)
                _logger.LogWarning("iiko guest categories unavailable for organizationId={OrgId}", organizationId);
            return response?.GuestCategories;
        }

        public async Task<List<IikoDiscountType>?> GetDiscountTypesAsync(
            string accessToken, Guid organizationId, CancellationToken ct = default)
        {
            var response = await PostAsync<IikoDiscountsResponse>(
                accessToken, "/api/1/discounts", new { organizationIds = new[] { organizationId } }, ct);
            if (response == null)
            {
                _logger.LogWarning("iiko discounts unavailable for organizationId={OrgId}", organizationId);
                return null;
            }
            return (response.Discounts ?? new())
                .Where(b => b.OrganizationId == organizationId || b.OrganizationId == Guid.Empty)
                .SelectMany(b => b.Items ?? new())
                .ToList();
        }

        public Task<bool> AddCustomerCategoryAsync(
            string accessToken, Guid organizationId, Guid customerId, Guid categoryId, CancellationToken ct = default)
            // iiko spesifikasiyası: customer_category/add (customer/category/add → 404 "Endpoint not found")
            => PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer_category/add",
                new { organizationId, customerId, categoryId }, ct);

        public Task<bool> RemoveCustomerCategoryAsync(
            string accessToken, Guid organizationId, Guid customerId, Guid categoryId, CancellationToken ct = default)
            => PostRawAsync(accessToken, "/api/1/loyalty/iiko/customer_category/remove",
                new { organizationId, customerId, categoryId }, ct);

        public Task<IikoApiResult<IikoCustomerTransactionsResponse>> GetCustomerTransactionsByDateAsync(
            string accessToken, Guid organizationId, Guid customerId, DateTime dateFrom, DateTime dateTo,
            int pageNumber, int pageSize, CancellationToken ct = default)
        {
            // iiko tarix formatı "yyyy-MM-dd HH:mm:ss.fff"; Dictionary — açarlar olduğu kimi gedir.
            var payload = new Dictionary<string, object>
            {
                ["organizationId"] = organizationId,
                ["customerId"] = customerId,
                ["dateFrom"] = dateFrom.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
                ["dateTo"] = dateTo.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture),
                ["pageNumber"] = pageNumber,
                ["pageSize"] = pageSize
            };
            return PostWithStatusAsync<IikoCustomerTransactionsResponse>(
                accessToken, "/api/1/loyalty/iiko/customer/transactions/by_date", payload, ct);
        }

        // ── Private helpers ──

        private async Task<T?> PostAsync<T>(string? accessToken, string path, object payload, CancellationToken ct)
        {
            var url = BaseUrl + path;
            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url);

            if (!string.IsNullOrEmpty(accessToken))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            request.Content = JsonContent.Create(payload, options: JsonOptions);

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "iiko API request to {Path} failed", path);
                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("iiko API {Path} returned {Status}: {Body}", path, response.StatusCode, body);
                return default;
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
        }

        private async Task<IikoApiResult<T>> PostWithStatusAsync<T>(string? accessToken, string path, object payload, CancellationToken ct)
        {
            var url = BaseUrl + path;
            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url);

            if (!string.IsNullOrEmpty(accessToken))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            request.Content = JsonContent.Create(payload, options: JsonOptions);

            try
            {
                var response = await client.SendAsync(request, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                _logger.LogDebug("iiko API {Path} → {Status}: {Body}", path, (int)response.StatusCode, body);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("iiko API {Path} returned {Status}: {Body}", path, response.StatusCode, body);
                    return IikoApiResult<T>.Failure((int)response.StatusCode, body, ExtractErrorDescription(body));
                }

                var data = string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize<T>(body, JsonOptions);
                return IikoApiResult<T>.Ok(data, (int)response.StatusCode, body);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "iiko API request to {Path} failed", path);
                return IikoApiResult<T>.Failure(0, null, ex.Message);
            }
        }

        private static string? ExtractErrorDescription(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return body;
                foreach (var key in new[] { "errorDescription", "error", "message", "title" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                        return el.GetString();
                }
                return body;
            }
            catch
            {
                return body;
            }
        }

        private async Task<bool> PostRawAsync(string? accessToken, string path, object payload, CancellationToken ct)
        {
            var url = BaseUrl + path;
            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url);

            if (!string.IsNullOrEmpty(accessToken))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            request.Content = JsonContent.Create(payload, options: JsonOptions);

            try
            {
                var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    _logger.LogWarning("iiko API {Path} returned {Status}: {Body}", path, response.StatusCode, body);
                }
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "iiko API request to {Path} failed", path);
                return false;
            }
        }

        private class NomenclatureV2ProductPage
        {
            public List<NomenclatureV2Product>? Items { get; set; }
            public int? TotalCount { get; set; }
        }

        private class NomenclatureV2Product
        {
            public Guid ProductId { get; set; }
            public string? Name { get; set; }
            public string? Code { get; set; }
            public string? ProductArticle { get; set; }
            public Guid? ParentGroupId { get; set; }
            public Guid? CategoryId { get; set; }
            public string? Type { get; set; }
            public bool IsDeleted { get; set; }
        }

        private class NomenclatureV2GroupPage
        {
            public List<NomenclatureV2Group>? Groups { get; set; }
        }

        private class NomenclatureV2Group
        {
            public Guid GroupId { get; set; }
            public string? Name { get; set; }
            public Guid? ParentId { get; set; }
            public bool IsDeleted { get; set; }
        }

        private class NomenclatureV1CategoryPage
        {
            public List<IikoProductCategory>? Items { get; set; }
            public int? TotalCount { get; set; }
        }

        private class IikoTokenResponse
        {
            public string? Token { get; set; }
        }

        private class IikoOrganizationsResponse
        {
            public IikoOrganization[]? Organizations { get; set; }
        }

        private class IikoTerminalGroupsResponse
        {
            public List<IikoTerminalGroupBlock>? TerminalGroups { get; set; }
        }

        private class IikoLoyaltyProgramsResponse
        {
            public List<IikoLoyaltyProgram>? Programs { get; set; }
        }

        private class IikoLoyaltyProgramsDetailedResponse
        {
            public List<IikoLoyaltyProgramDetail>? Programs { get; set; }
        }
    }
}
