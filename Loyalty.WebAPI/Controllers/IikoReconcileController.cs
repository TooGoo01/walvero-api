using Loyalty.Business.Services.Abstractions.Main;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Loyalty.WebAPI.Controllers
{
    /// <summary>
    /// Super admin: kassa (iiko) loyalty tranzaksiyaları ↔ Walvero sifarişləri tutuşdurması.
    /// Plugin-in göndərmədiyi sifarişləri tapır (GET) və seçilmiş müştərilər üçün yenidən emal edir (POST replay, dryRun default).
    /// </summary>
    [Route("api/admin/iiko-reconcile")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = "SuperAdminOnly")]
    public class IikoReconcileController : ControllerBase
    {
        private readonly IPosIikoReconcileService _service;
        private readonly IPosCustomerIikoService _customerIiko;

        public IikoReconcileController(IPosIikoReconcileService service, IPosCustomerIikoService customerIiko)
        {
            _service = service;
            _customerIiko = customerIiko;
        }

        /// <summary>
        /// Walvero kartı + kassa cüzdanı eyni hədəfə (məs. ikiqat xoş gəldin düzəlişi).
        /// Body: {customerId, target, expectedIiko, expectedWalvero, reason, dryRun:true}
        /// </summary>
        [HttpPost("set-balance")]
        public async Task<IActionResult> SetBalance([FromQuery] int tenantId, [FromBody] Loyalty.Business.Dtos.Post.Main.IikoSetBalanceDto dto, CancellationToken ct = default)
        {
            var result = await _customerIiko.SetBalanceAsync(tenantId, dto, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        /// <summary>?tenantId=56&amp;from=2026-11-05&amp;to=2026-12-06&amp;skip=0&amp;take=100&amp;onlyMissing=true&amp;customerId=&amp;withBalances=false</summary>
        [HttpGet]
        public async Task<IActionResult> Report(
            [FromQuery] int tenantId, [FromQuery] DateTime from, [FromQuery] DateTime to,
            [FromQuery] int skip = 0, [FromQuery] int take = 100, [FromQuery] bool onlyMissing = true,
            [FromQuery] int? customerId = null, [FromQuery] bool withBalances = false,
            CancellationToken ct = default)
        {
            var result = await _service.ReconcileAsync(tenantId, from, to, skip, take, onlyMissing, customerId, withBalances, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        /// <summary>Body: {from, to, customerIds:[..], orderIds?:[..], dryRun:true}</summary>
        [HttpPost("replay")]
        public async Task<IActionResult> Replay([FromQuery] int tenantId, [FromBody] IikoReconcileReplayDto dto, CancellationToken ct = default)
        {
            var result = await _service.ReplayAsync(tenantId, dto, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }
    }
}
