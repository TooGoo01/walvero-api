using System.Text.Json;
using Hangfire;
using Loyalty.Business.Results;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Context;
using Loyalty.DataAccess.Entities.Main;
using Loyalty.DataAccess.Repositories.Abstractions.Main;
using Loyalty.Infrastructure.Utilities.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Loyalty.Business.Services.Implementations.Main
{
    public sealed class PosIikoReconcileService : IPosIikoReconcileService
    {
        private const string IikoSource = "iiko_pos";
        private const int PageSize = 100;
        private const int MaxPagesPerCustomer = 20;
        private const int MaxTake = 100;

        private readonly ITenantIntegrationRepository _integrationRepo;
        private readonly ITenantIntegrationVenueRepository _venueRepo;
        private readonly ISensitiveDataProtector _protector;
        private readonly IIikoPosApiClient _iiko;
        private readonly IPosCustomerIikoService _customerIiko;
        private readonly IBackgroundJobClient _jobClient;
        private readonly LoyaltyWalletDbContext _db;
        private readonly ILogger<PosIikoReconcileService> _logger;

        public PosIikoReconcileService(
            ITenantIntegrationRepository integrationRepo,
            ITenantIntegrationVenueRepository venueRepo,
            ISensitiveDataProtector protector,
            IIikoPosApiClient iiko,
            IPosCustomerIikoService customerIiko,
            IBackgroundJobClient jobClient,
            LoyaltyWalletDbContext db,
            ILogger<PosIikoReconcileService> logger)
        {
            _integrationRepo = integrationRepo;
            _venueRepo = venueRepo;
            _protector = protector;
            _iiko = iiko;
            _customerIiko = customerIiko;
            _jobClient = jobClient;
            _db = db;
            _logger = logger;
        }

        private sealed class IntegrationCtx
        {
            public TenantIntegration Integration = null!;
            public string? Token;
            public Guid? OrgId;
            public List<TenantIntegrationVenue> Venues = new();
        }

        private sealed class CustomerRef
        {
            public int CustomerId;
            public string? Name;
            public Guid IikoCustomerId;
            public int IntegrationId;
        }

        public async Task<ServiceResult<IikoReconcileReportDto>> ReconcileAsync(
            int tenantId, DateTime from, DateTime to, int skip, int take, bool onlyMissing,
            int? customerId = null, bool withBalances = false, CancellationToken ct = default)
        {
            if (to <= from) return ServiceResult<IikoReconcileReportDto>.Fail("'to' 'from'-dan böyük olmalıdır.");
            var integrations = await LoadIntegrationsAsync(tenantId, ct);
            if (integrations.Count == 0) return ServiceResult<IikoReconcileReportDto>.Fail("Kassa (iiko) inteqrasiyası tapılmadı.");

            take = Math.Clamp(take, 1, MaxTake);
            skip = Math.Max(0, skip);
            var all = await MappedCustomersAsync(tenantId, integrations,
                customerId.HasValue ? new HashSet<int> { customerId.Value } : null, ct);
            if (customerId.HasValue)
            {
                if (all.Count == 0) return ServiceResult<IikoReconcileReportDto>.Fail("Müştərinin kassa qonağı ilə bağlantısı (mapping) yoxdur.");
                skip = 0;
                withBalances = true;
            }

            var report = new IikoReconcileReportDto
            {
                TenantId = tenantId, From = from, To = to,
                TotalCustomers = all.Count, Skip = skip, Take = take
            };

            var page = all.Skip(skip).Take(take).ToList();
            var orders = await CollectOrdersAsync(integrations, page, from, to, report, captureSample: skip == 0, ct);
            await MatchAsync(orders, ct);
            await FindWalveroOnlyAsync(page, orders, from, to, report, ct);

            report.IikoOrders = orders.Count;
            report.Matched = orders.Count(o => o.Matched);
            report.Missing = orders.Count(o => !o.Matched);
            report.MissingIikoEarn = orders.Where(o => !o.Matched).Sum(o => o.IikoEarn);
            report.EarnMismatch = orders.Count(o => o.EarnDiff is { } d && Math.Abs(d) >= 0.01m);
            report.EarnDiffTotal = orders.Sum(o => o.EarnDiff ?? 0m);
            if (withBalances)
                report.Customers = await BuildCustomerSummariesAsync(tenantId, page, orders, report.NonOrderTransactions, report.WalveroOnlyOrders, ct);
            report.ByTerminal = orders
                .GroupBy(o => o.TerminalGroupId ?? "")
                .Select(g => new IikoReconcileTerminalStatDto
                {
                    TerminalGroupId = g.Key == "" ? null : g.Key,
                    BranchName = g.First().BranchName,
                    IikoOrders = g.Count(),
                    Missing = g.Count(o => !o.Matched)
                })
                .OrderByDescending(s => s.Missing)
                .ToList();
            report.Orders = orders
                .Where(o => !onlyMissing || !o.Matched)
                .OrderBy(o => o.When)
                .ToList();

            _logger.LogInformation(
                "iiko reconcile: TenantId={TenantId}, From={From}, To={To}, Skip={Skip}, Take={Take}, Customers={Customers}, IikoOrders={Orders}, Missing={Missing}, MissingEarn={MissingEarn}",
                tenantId, from, to, skip, take, report.CustomersScanned, report.IikoOrders, report.Missing, report.MissingIikoEarn);
            return ServiceResult<IikoReconcileReportDto>.Ok(report);
        }

        public async Task<ServiceResult<IikoReconcileReplayResultDto>> ReplayAsync(
            int tenantId, IikoReconcileReplayDto dto, CancellationToken ct = default)
        {
            if (dto.To <= dto.From) return ServiceResult<IikoReconcileReplayResultDto>.Fail("'to' 'from'-dan böyük olmalıdır.");
            if (dto.CustomerIds == null || dto.CustomerIds.Count == 0)
                return ServiceResult<IikoReconcileReplayResultDto>.Fail("customerIds tələb olunur.");
            if (dto.CustomerIds.Count > MaxTake)
                return ServiceResult<IikoReconcileReplayResultDto>.Fail($"Bir sorğuda ən çox {MaxTake} müştəri.");

            var integrations = await LoadIntegrationsAsync(tenantId, ct);
            if (integrations.Count == 0) return ServiceResult<IikoReconcileReplayResultDto>.Fail("Kassa (iiko) inteqrasiyası tapılmadı.");

            var customers = await MappedCustomersAsync(tenantId, integrations, dto.CustomerIds.ToHashSet(), ct);
            var scratch = new IikoReconcileReportDto();
            var orders = await CollectOrdersAsync(integrations, customers, dto.From, dto.To, scratch, captureSample: false, ct);
            await MatchAsync(orders, ct);

            var wanted = dto.OrderIds is { Count: > 0 }
                ? dto.OrderIds.Select(o => o.Trim().ToLowerInvariant()).ToHashSet()
                : null;
            var missing = orders
                .Where(o => !o.Matched && (wanted == null || wanted.Contains(o.OrderId)))
                .OrderBy(o => o.When)
                .ToList();

            var result = new IikoReconcileReplayResultDto { DryRun = dto.DryRun, Orders = missing, Errors = scratch.Errors };
            if (dto.DryRun) return ServiceResult<IikoReconcileReplayResultDto>.Ok(result, $"{missing.Count} sifariş yenidən emal olunacaq (dryRun).");

            foreach (var o in missing)
            {
                var integration = integrations.FirstOrDefault(i => i.Integration.Id == customers.First(c => c.CustomerId == o.CustomerId).IntegrationId);
                var terminalGroupId = o.TerminalGroupId
                                      ?? integration?.Venues.Select(v => v.ExternalTerminalGroupId).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                                      ?? integration?.Integration.ExternalTerminalGroupId;
                if (string.IsNullOrWhiteSpace(terminalGroupId))
                {
                    result.Errors.Add($"{o.OrderId}: terminal qrupu təyin edilə bilmədi.");
                    continue;
                }

                // Kassa loyalty tranzaksiyasında məhsul/ödəniş tərkibi yoxdur → yalnız TotalSum ilə emal
                // (məhsul istisnaları və kompliment çıxılması tətbiq olunmur).
                var req = new IikoOrderEventRequest
                {
                    EventType = "OrderClosed",
                    OrderId = o.OrderId,
                    OrderNumber = o.OrderNumber,
                    TotalSum = o.OrderSum,
                    FullSum = o.OrderSum,
                    TerminalGroupId = terminalGroupId,
                    ExternalCustomerId = o.IikoCustomerId
                };
                try
                {
                    var jobId = _jobClient.Enqueue<PosBatchOperationJob>(j => j.ProcessByTerminalGroupAsync(req, CancellationToken.None));
                    result.JobIds.Add(jobId);
                    result.Enqueued++;
                    _logger.LogInformation(
                        "iiko reconcile REPLAY enqueued. TenantId={TenantId}, jobId={JobId}, orderId={OrderId}, customerId={CustomerId}, totalSum={TotalSum}, terminalGroupId={TerminalGroupId}",
                        tenantId, jobId, o.OrderId, o.CustomerId, o.OrderSum, terminalGroupId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "iiko reconcile REPLAY enqueue failed. orderId={OrderId}", o.OrderId);
                    result.Errors.Add($"{o.OrderId}: enqueue xətası — {ex.Message}");
                }
            }
            return ServiceResult<IikoReconcileReplayResultDto>.Ok(result, $"{result.Enqueued} sifariş emal növbəsinə göndərildi.");
        }

        // ── internals ──

        private async Task<List<IntegrationCtx>> LoadIntegrationsAsync(int tenantId, CancellationToken ct)
        {
            var list = new List<IntegrationCtx>();
            var integrations = (await _integrationRepo.GetAllActiveByTenantAsync(tenantId, ct) ?? new List<TenantIntegration>())
                .Where(i => i.IntegrationType?.Source == IikoSource);
            foreach (var integration in integrations)
            {
                var venues = await _venueRepo.GetActiveByIntegrationAsync(integration.Id, ct);
                Guid? org = null;
                foreach (var v in venues)
                    if (Guid.TryParse(v.ExternalVenueId, out var vOrg)) { org = vOrg; break; }
                if (org == null && Guid.TryParse(integration.ExternalVenueId, out var iOrg)) org = iOrg;
                list.Add(new IntegrationCtx
                {
                    Integration = integration,
                    Token = await GetTokenAsync(integration, ct),
                    OrgId = org,
                    Venues = venues
                });
            }
            return list;
        }

        /// <summary>Kassa qonağına bağlı (mapping-i olan) aktiv müştərilər; iiko qonağı org-lar arası ortaq olduğu üçün iiko id üzrə tək.</summary>
        private async Task<List<CustomerRef>> MappedCustomersAsync(int tenantId, List<IntegrationCtx> integrations, HashSet<int>? only, CancellationToken ct)
        {
            var ids = integrations.Select(i => i.Integration.Id).ToList();
            var q = _db.Set<PosCustomerMapping>().AsNoTracking()
                .Where(m => ids.Contains(m.TenantIntegrationId) && m.IsActive && m.Customer.TenantId == tenantId && m.Customer.IsActive);
            if (only != null) q = q.Where(m => only.Contains(m.CustomerId));
            var rows = await q
                .OrderBy(m => m.CustomerId)
                .Select(m => new { m.CustomerId, m.ExternalCustomerId, m.TenantIntegrationId, m.Customer.FirstName, m.Customer.LastName })
                .ToListAsync(ct);

            var seen = new HashSet<Guid>();
            var result = new List<CustomerRef>();
            foreach (var r in rows)
            {
                if (!Guid.TryParse(r.ExternalCustomerId, out var iikoId) || !seen.Add(iikoId)) continue;
                result.Add(new CustomerRef
                {
                    CustomerId = r.CustomerId,
                    Name = $"{r.FirstName} {r.LastName}".Trim(),
                    IikoCustomerId = iikoId,
                    IntegrationId = r.TenantIntegrationId
                });
            }
            return result;
        }

        private async Task<List<IikoReconcileOrderDto>> CollectOrdersAsync(
            List<IntegrationCtx> integrations, List<CustomerRef> customers, DateTime from, DateTime to,
            IikoReconcileReportDto report, bool captureSample, CancellationToken ct)
        {
            var branchByTerminal = integrations
                .SelectMany(i => i.Venues)
                .Where(v => !string.IsNullOrWhiteSpace(v.ExternalTerminalGroupId))
                .GroupBy(v => v.ExternalTerminalGroupId!.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First().Branch?.Name ?? g.First().DisplayName);

            var orders = new Dictionary<string, IikoReconcileOrderDto>();
            foreach (var c in customers)
            {
                ct.ThrowIfCancellationRequested();
                var integ = integrations.FirstOrDefault(i => i.Integration.Id == c.IntegrationId);
                if (integ?.Token == null || integ.OrgId == null)
                {
                    report.CustomersFailed++;
                    AddError(report, $"Müştəri {c.CustomerId}: kassa token/org yoxdur.");
                    continue;
                }

                var failed = false;
                for (var pageNo = 0; pageNo < MaxPagesPerCustomer; pageNo++)
                {
                    var r = await _iiko.GetCustomerTransactionsByDateAsync(integ.Token, integ.OrgId.Value, c.IikoCustomerId, from, to, pageNo, PageSize, ct);
                    if (!r.Success)
                    {
                        failed = true;
                        AddError(report, $"Müştəri {c.CustomerId}: kassa HTTP {r.StatusCode} {r.ErrorDescription}");
                        break;
                    }
                    if (captureSample && report.SampleRaw == null) report.SampleRaw = FirstRawTransaction(r.RawBody);

                    var txs = r.Data!.Transactions ?? new List<IikoLoyaltyTransaction>();
                    foreach (var tx in txs)
                    {
                        if (tx.IsIgnored == true) continue;
                        var rawOrderId = !string.IsNullOrWhiteSpace(tx.OrderId) ? tx.OrderId : tx.PosOrderId;
                        if (!Guid.TryParse(rawOrderId, out var orderGuid) || orderGuid == Guid.Empty)
                        {
                            // Sifarişsiz hərəkət (əl ilə topup/chargeoff, kampaniya, idxal) — drift-i izah edir
                            if ((tx.Sum ?? 0m) != 0m && report.NonOrderTransactions.Count < 1000)
                                report.NonOrderTransactions.Add(new IikoReconcileNonOrderTxDto
                                {
                                    CustomerId = c.CustomerId,
                                    CustomerName = c.Name,
                                    When = tx.WhenCreated ?? tx.OrderCreateDate,
                                    Sum = tx.Sum ?? 0m,
                                    Type = tx.TypeName ?? TypeText(tx.Type),
                                    Comment = tx.Comment
                                });
                            continue;
                        }
                        var key = orderGuid.ToString();
                        if (!orders.TryGetValue(key, out var o))
                        {
                            o = new IikoReconcileOrderDto
                            {
                                OrderId = key,
                                CustomerId = c.CustomerId,
                                CustomerName = c.Name,
                                IikoCustomerId = c.IikoCustomerId.ToString()
                            };
                            orders[key] = o;
                        }
                        o.OrderNumber ??= tx.OrderNumber;
                        if (tx.OrderSum is > 0 && tx.OrderSum > o.OrderSum) o.OrderSum = tx.OrderSum.Value;
                        var when = tx.WhenCreatedOrder ?? tx.OrderCreateDate ?? tx.WhenCreated;
                        if (when != null && (o.When == null || string.CompareOrdinal(when, o.When) < 0)) o.When = when;
                        if (o.TerminalGroupId == null && Guid.TryParse(tx.TerminalGroupId, out var tg))
                        {
                            o.TerminalGroupId = tg.ToString();
                            o.BranchName = branchByTerminal.GetValueOrDefault(o.TerminalGroupId);
                        }
                        var type = tx.TypeName ?? TypeText(tx.Type);
                        var sum = tx.Sum ?? 0m;
                        if (IsWalletRefill(type)) o.IikoEarn += sum;
                        else if (IsWalletPay(type)) o.IikoRedeem += Math.Abs(sum);
                        else if (string.Equals(type, "CloseOrder", StringComparison.OrdinalIgnoreCase) && sum > o.OrderSum) o.OrderSum = sum;
                        if (!string.IsNullOrWhiteSpace(type) && !o.Types.Contains(type)) o.Types.Add(type);
                    }
                    if (txs.Count < PageSize) break;
                }
                if (failed) report.CustomersFailed++;
                else report.CustomersScanned++;
            }
            return orders.Values.ToList();
        }

        private async Task MatchAsync(List<IikoReconcileOrderDto> orders, CancellationToken ct)
        {
            if (orders.Count == 0) return;
            foreach (var chunk in orders.Chunk(500))
            {
                var keys = chunk.Select(o => $"iiko:{o.OrderId}:OrderClosed").ToList();
                var markers = await _db.Set<PosOrderMarker>().AsNoTracking()
                    .Where(m => keys.Contains(m.OrderKey))
                    .Select(m => new { m.OrderKey, m.EarnedValue, m.WalletRedeem })
                    .ToListAsync(ct);
                var earnKeys = keys.Select(k => k + ":earn").ToList();
                var legacyKeys = keys.Concat(earnKeys).ToList();
                var txs = await _db.Set<Transaction>().AsNoTracking()
                    .Where(t => t.OrderId != null && legacyKeys.Contains(t.OrderId))
                    .Select(t => new { t.OrderId, t.Points })
                    .ToListAsync(ct);

                foreach (var o in chunk)
                {
                    var key = $"iiko:{o.OrderId}:OrderClosed";
                    var m = markers.FirstOrDefault(x => x.OrderKey == key);
                    var earnTx = txs.FirstOrDefault(x => x.OrderId == key + ":earn");
                    var legacy = txs.FirstOrDefault(x => x.OrderId == key);
                    o.Matched = m != null || earnTx != null || legacy != null;
                    o.WalveroEarn = m?.EarnedValue ?? earnTx?.Points;
                    o.WalveroRedeem = m?.WalletRedeem;
                    if (o.Matched) o.EarnDiff = Math.Round(o.IikoEarn - (o.WalveroEarn ?? 0m), 2);
                }
            }
        }

        private async Task<List<IikoReconcileCustomerDto>> BuildCustomerSummariesAsync(
            int tenantId, List<CustomerRef> customers, List<IikoReconcileOrderDto> orders,
            List<IikoReconcileNonOrderTxDto> nonOrder, List<IikoReconcileWalveroOnlyDto> walveroOnly, CancellationToken ct)
        {
            var list = new List<IikoReconcileCustomerDto>();
            foreach (var c in customers)
            {
                var mine = orders.Where(o => o.CustomerId == c.CustomerId).ToList();
                var row = new IikoReconcileCustomerDto
                {
                    CustomerId = c.CustomerId,
                    Name = c.Name,
                    IikoCustomerId = c.IikoCustomerId.ToString(),
                    MissingOrders = mine.Count(o => !o.Matched),
                    MissingIikoEarn = mine.Where(o => !o.Matched).Sum(o => o.IikoEarn),
                    MissingIikoRedeem = mine.Where(o => !o.Matched).Sum(o => o.IikoRedeem),
                    MatchedEarnDiff = mine.Sum(o => o.EarnDiff ?? 0m),
                    NonOrderSum = nonOrder.Where(t => t.CustomerId == c.CustomerId).Sum(t => t.Sum)
                };
                row.WalveroOnlyOrders = walveroOnly.Count(w => w.CustomerId == c.CustomerId);
                row.WalveroOnlyEarn = walveroOnly.Where(w => w.CustomerId == c.CustomerId).Sum(w => w.WalveroEarn);
                try
                {
                    // Mövcud admin sinxron dialoqunun məntiqi (cüzdan seçimi, mapping/barcode/telefon axtarışı)
                    var st = await _customerIiko.GetStatusAsync(tenantId, c.CustomerId, null, null, ct);
                    if (st.Success && st.Data != null)
                    {
                        row.WalveroBalance = st.Data.OurCards.FirstOrDefault(x => x.IsDefault)?.CurrentPoints;
                        var v = st.Data.Venues.FirstOrDefault(x => x.Found && x.IikoBalance != null);
                        row.IikoBalance = v?.IikoBalance;
                        if (row.WalveroBalance != null && row.IikoBalance != null)
                            row.Diff = Math.Round(row.WalveroBalance.Value - row.IikoBalance.Value, 2);
                        if (v == null)
                            row.Note = st.Data.Venues.Select(x => x.Error ?? x.LookupNote).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                    }
                    else row.Note = st.Message;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "iiko reconcile: balance status failed. CustomerId={CustomerId}", c.CustomerId);
                    row.Note = "Xəta: " + ex.Message;
                }
                list.Add(row);
            }
            return list.OrderByDescending(r => Math.Abs(r.Diff ?? 0m)).ToList();
        }

        private static bool IsWalletRefill(string? type)
            => type != null && (type.StartsWith("Refill", StringComparison.OrdinalIgnoreCase)
                                || type.Contains("Bonus", StringComparison.OrdinalIgnoreCase));

        private static bool IsWalletPay(string? type)
            => type != null && (type.StartsWith("Pay", StringComparison.OrdinalIgnoreCase)
                                || type.Contains("ChargeOff", StringComparison.OrdinalIgnoreCase)
                                || type.Contains("Withdraw", StringComparison.OrdinalIgnoreCase));

        /// <summary>Walvero markerləri (iiko OrderClosed) — kassa loyalty tarixçəsində olmayanlar.</summary>
        private async Task FindWalveroOnlyAsync(List<CustomerRef> customers, List<IikoReconcileOrderDto> iikoOrders,
            DateTime from, DateTime to, IikoReconcileReportDto report, CancellationToken ct)
        {
            if (customers.Count == 0) return;
            var ids = customers.Select(c => c.CustomerId).ToList();
            var names = customers.ToDictionary(c => c.CustomerId, c => c.Name);
            var cards = await _db.Set<LoyaltyCard>().AsNoTracking()
                .Where(c => ids.Contains(c.CustomerId))
                .Select(c => new { c.Id, c.CustomerId })
                .ToListAsync(ct);
            var cardIds = cards.Select(c => c.Id).ToList();
            var custByCard = cards.ToDictionary(c => c.Id, c => c.CustomerId);
            var fromUtc = from.AddHours(-12);
            var toUtc = to.AddHours(12);
            var markers = await _db.Set<PosOrderMarker>().AsNoTracking()
                .Where(m => cardIds.Contains(m.LoyaltyCardId) && m.Source != "rkeeper"
                            && m.EventType == "OrderClosed" && m.RegDate >= fromUtc && m.RegDate <= toUtc)
                .Select(m => new { m.ExternalOrderId, m.OrderKey, m.OrderNumber, m.RegDate, m.LoyaltyCardId, m.BranchId, m.TotalSum, m.EarnedValue })
                .ToListAsync(ct);

            var known = iikoOrders.Select(o => o.OrderId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var m in markers.OrderBy(m => m.RegDate))
            {
                var oid = m.ExternalOrderId;
                if (string.IsNullOrWhiteSpace(oid) && m.OrderKey.StartsWith("iiko:"))
                    oid = m.OrderKey.Split(':').ElementAtOrDefault(1);
                if (!Guid.TryParse(oid, out var g) || known.Contains(g.ToString())) continue;
                var cid = custByCard[m.LoyaltyCardId];
                report.WalveroOnlyOrders.Add(new IikoReconcileWalveroOnlyDto
                {
                    OrderId = g.ToString(),
                    OrderNumber = m.OrderNumber,
                    RegDate = m.RegDate,
                    CustomerId = cid,
                    CustomerName = names.GetValueOrDefault(cid),
                    BranchId = m.BranchId,
                    TotalSum = m.TotalSum,
                    WalveroEarn = m.EarnedValue
                });
            }
            report.WalveroOnly = report.WalveroOnlyOrders.Count;
            report.WalveroOnlyEarn = report.WalveroOnlyOrders.Sum(x => x.WalveroEarn);
        }

        private static void AddError(IikoReconcileReportDto report, string msg)
        {
            if (report.Errors.Count < 50) report.Errors.Add(msg);
        }

        private static string? TypeText(JsonElement? el)
            => el is { } e ? e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.Number => e.GetRawText(),
                _ => null
            } : null;

        private static string? FirstRawTransaction(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0)
                        return p.Value[0].GetRawText();
                return null;
            }
            catch
            {
                return null;
            }
        }

        private async Task<string?> GetTokenAsync(TenantIntegration integration, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(integration.ApiTokenEncrypted)) return null;
            var apiLogin = _protector.Decrypt(integration.ApiTokenEncrypted);
            if (string.IsNullOrEmpty(apiLogin)) return null;
            var clientSecret = string.IsNullOrEmpty(integration.ApiSecretEncrypted) ? null : _protector.Decrypt(integration.ApiSecretEncrypted);
            return await _iiko.GetAccessTokenAsync(apiLogin, integration.ApiAppId, clientSecret, ct: ct);
        }
    }
}
