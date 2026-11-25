using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.WebAPI.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Loyalty.WebAPI.Controllers
{
    /// <summary>
    /// Bonussuz sifariş qaydaları (yalnız super admin): sifarişdə seçilmiş ödəniş və ya endirim növü varsa
    /// bütün sifariş üzrə cashback / möhür / ilk sifariş bonusu yazılmır.
    /// </summary>
    [Route("api/tenant-integrations/{tenantIntegrationId:int}/earn-block-rules")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = "SuperAdminOnly")]
    public class PosEarnBlockRuleController : ControllerBase
    {
        private readonly IPosEarnBlockRuleService _service;
        private readonly ITenantProvider _tenantProvider;

        public PosEarnBlockRuleController(IPosEarnBlockRuleService service, ITenantProvider tenantProvider)
        {
            _service = service;
            _tenantProvider = tenantProvider;
        }

        private int CurrentUserId => int.TryParse(_tenantProvider.CurrentUserId, out var uid) ? uid : 1;

        /// <summary>Qaydalar + sifarişlərdə görünmüş ödəniş və endirim növləri (seçim üçün).</summary>
        [HttpGet]
        public async Task<IActionResult> Get(int tenantIntegrationId, CancellationToken ct)
        {
            var r = await _service.GetAsync(tenantIntegrationId, ct);
            return r.Success ? Ok(r.Data) : BadRequest(r.Message);
        }

        [HttpPost]
        public async Task<IActionResult> Add(int tenantIntegrationId, [FromBody] PosEarnBlockRuleCreateDto dto, CancellationToken ct)
        {
            var r = await _service.AddAsync(tenantIntegrationId, dto, CurrentUserId, ct);
            return r.Success ? Ok(r.Data) : BadRequest(r.Message);
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int tenantIntegrationId, int id, CancellationToken ct)
        {
            var r = await _service.DeleteAsync(tenantIntegrationId, id, ct);
            return r.Success ? Ok() : BadRequest(r.Message);
        }
    }
}
