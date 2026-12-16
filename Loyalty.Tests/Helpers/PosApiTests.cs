using Loyalty.Business.Helpers;
using FluentAssertions;
using Loyalty.Business.Models.PosApi;
using Loyalty.Business.Services.Implementations.Main;
using Loyalty.DataAccess.Entities.Main;

namespace Loyalty.Tests.Helpers;

/// <summary>POS Loyalty API v1 — close yoxlaması, OTP avtorizasiyası, sifariş map-i, versiyalama.</summary>
public class PosApiTests
{
    private static PosOrderCloseRequest Close(params PosPaymentDto[] payments) => new()
    {
        OrderId = "8F2C1A7E",
        CardId = "1001",
        ClosedAt = DateTimeOffset.Parse("2026-12-16T14:05:00+04:00"),
        Total = payments.Sum(p => p.Amount),
        Items = new List<PosOrderItemDto>
        {
            new() { Sku = "00231", Name = "Croissant", CategoryCode = "DESSERT", GroupCode = "CROISSANT", Quantity = 2, Price = 6, Amount = 12 }
        },
        Payments = payments.ToList()
    };

    private static PosPaymentDto Pay(string type, decimal amount, string? auth = null) =>
        new() { Type = type, Code = type == "bonus" ? "115" : "1", Name = type == "bonus" ? "Walvero" : "Cash", Amount = amount, AuthorizationId = auth };

    private static PosBonusOtp Auth(decimal amount = 8m, string order = "8F2C1A7E", int card = 1001,
        PosBonusOtpStatus status = PosBonusOtpStatus.Verified, DateTime? expires = null, DateTime? used = null) => new()
    {
        OrderId = order,
        LoyaltyCardId = card,
        Amount = amount,
        Status = status,
        AuthorizationId = "A-1",
        AuthorizationExpiresUtc = expires ?? Now.AddMinutes(10),
        UsedUtc = used
    };

    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

    // ── ValidateClose ──

    [Fact]
    public void ValidateClose_valid_mixed_payment_passes()
        => PosApiService.ValidateClose(Close(Pay("bonus", 8), Pay("card", 16))).Should().BeNull();

    [Fact]
    public void ValidateClose_sum_mismatch_returns_amount_mismatch()
    {
        var r = Close(Pay("cash", 10));
        r.Total = 12;
        var res = PosApiService.ValidateClose(r);
        res!.ErrorCode.Should().Be(PosApiErrors.AmountMismatch);
        res.HttpStatus.Should().Be(400);
    }

    [Fact]
    public void ValidateClose_unknown_payment_type_is_invalid()
        => PosApiService.ValidateClose(Close(Pay("voucher", 10)))!.ErrorCode.Should().Be(PosApiErrors.InvalidRequest);

    [Fact]
    public void ValidateClose_requires_card_and_order()
    {
        var r = Close(Pay("cash", 10));
        r.CardId = null;
        PosApiService.ValidateClose(r)!.ErrorCode.Should().Be(PosApiErrors.InvalidRequest);
        r = Close(Pay("cash", 10));
        r.OrderId = new string('x', PosApiService.MaxOrderIdLength + 1);
        PosApiService.ValidateClose(r)!.ErrorCode.Should().Be(PosApiErrors.InvalidRequest);
    }

    // ── CheckAuthorization ──

    [Fact]
    public void Authorization_valid_for_same_or_lower_amount()
    {
        PosApiService.CheckAuthorization(Auth(), "8F2C1A7E", 1001, 8m, Now).Should().BeNull();
        PosApiService.CheckAuthorization(Auth(), "8F2C1A7E", 1001, 5m, Now).Should().BeNull();
    }

    [Fact]
    public void Authorization_missing_or_unverified_requires_otp()
    {
        PosApiService.CheckAuthorization(null, "8F2C1A7E", 1001, 8m, Now)!.Value.Code.Should().Be(PosApiErrors.OtpRequired);
        PosApiService.CheckAuthorization(Auth(status: PosBonusOtpStatus.Pending), "8F2C1A7E", 1001, 8m, Now)!.Value.Code.Should().Be(PosApiErrors.OtpRequired);
    }

    [Fact]
    public void Authorization_bound_to_order_and_card()
    {
        PosApiService.CheckAuthorization(Auth(), "OTHER", 1001, 8m, Now)!.Value.Code.Should().Be(PosApiErrors.OtpRequired);
        PosApiService.CheckAuthorization(Auth(), "8F2C1A7E", 2002, 8m, Now)!.Value.Code.Should().Be(PosApiErrors.OtpRequired);
    }

    [Fact]
    public void Authorization_amount_above_confirmed_is_rejected()
        => PosApiService.CheckAuthorization(Auth(8m), "8F2C1A7E", 1001, 8.01m, Now)!.Value.Code.Should().Be(PosApiErrors.AuthorizationAmountExceeded);

    [Fact]
    public void Authorization_expired_unless_already_used_for_this_order()
    {
        PosApiService.CheckAuthorization(Auth(expires: Now.AddSeconds(-1)), "8F2C1A7E", 1001, 8m, Now)!.Value.Code.Should().Be(PosApiErrors.OtpExpired);
        // Kassa növbəsindən təkrar göndəriş (duplicate/replaced) — müddətdən sonra da keçərli
        PosApiService.CheckAuthorization(Auth(expires: Now.AddDays(-2), used: Now.AddDays(-2)), "8F2C1A7E", 1001, 8m, Now).Should().BeNull();
    }

    // ── BuildOrderEvent ──

    [Fact]
    public void BuildOrderEvent_bonus_payment_carries_card_credential()
    {
        var card = new LoyaltyCard { Id = 1001, CardNumber = "789607890001" };
        var evt = PosApiService.BuildOrderEvent(Close(Pay("bonus", 8, "A-1"), Pay("card", 16)), card, "5:8F2C1A7E", isReturn: false);

        evt.SourcePrefix.Should().Be("pos_api");
        evt.EventType.Should().Be("OrderClosed");
        evt.TotalSum.Should().Be(24m);
        evt.CustomerCardNumber.Should().Be("789607890001");
        evt.Payments.Should().HaveCount(2);
        evt.Payments.Single(p => p.PaymentTypeId == "115").Credential.Should().Be("789607890001");
        evt.Payments.Single(p => p.PaymentTypeId == "1").Credential.Should().BeNull();
        evt.Items.Single().ProductId.Should().Be("00231");
        evt.Items.Single().CategoryId.Should().Be("DESSERT");
    }

    [Fact]
    public void ValidateClose_accepts_credit_payment()
        => PosApiService.ValidateClose(Close(Pay("card", 10), Pay("credit", 6))).Should().BeNull();

    [Fact]
    public void BuildOrderEvent_credit_payment_is_excluded_from_earn()
    {
        var card = new LoyaltyCard { Id = 1001, CardNumber = "789607890001" };
        var evt = PosApiService.BuildOrderEvent(Close(Pay("card", 16), Pay("credit", 8)), card, "5:8F2C1A7E", isReturn: false);

        evt.Payments.Single(p => p.Sum == 8m).ExcludeFromEarn.Should().BeTrue();
        evt.Payments.Single(p => p.Sum == 16m).ExcludeFromEarn.Should().BeFalse();
        PosPaymentRules.NonEarnSum(evt.Payments).Should().Be(8m);
    }

    [Fact]
    public void BuildOrderEvent_return_has_no_payments()
    {
        var card = new LoyaltyCard { Id = 1001, CardNumber = "789607890001" };
        var evt = PosApiService.BuildOrderEvent(Close(Pay("bonus", 8)), card, "5:8F2C1A7E", isReturn: true);
        evt.EventType.Should().Be("OrderReturned");
        evt.Payments.Should().BeEmpty();
    }

    // ── Versiyalama (pos_api prefiksi) ──

    [Fact]
    public void ResolveCheckVersion_uses_pos_api_prefix()
    {
        var markers = new[] { ("pos_api:5:A:OrderClosed", 24m, 8m) };
        RkeeperLoyaltyService.ResolveCheckVersion("5:A", false, 24m, 8m, markers, PosApiService.Source).Duplicate.Should().BeTrue();

        var replaced = RkeeperLoyaltyService.ResolveCheckVersion("5:A", false, 24m, 0m, markers, PosApiService.Source);
        replaced.ReverseFirstOrderId.Should().Be("5:A");
        replaced.OrderId.Should().Be("5:A.r1");
        replaced.RefundOnReverse.Should().Be(8m);

        // rkeeper markerləri pos_api sifarişinə təsir etmir
        RkeeperLoyaltyService.ResolveCheckVersion("5:A", false, 24m, 8m, new[] { ("rkeeper:5:A:OrderClosed", 24m, 8m) }, PosApiService.Source)
            .Duplicate.Should().BeFalse();
    }

    // ── OTP köməkçiləri ──

    [Fact]
    public void MaskPhone_hides_middle_digits()
        => PosApiService.MaskPhone("+994501234566").Should().Be("+994 50 ***-**-66");

    [Fact]
    public void HashCode_depends_on_order_and_code()
    {
        PosApiService.HashCode("A", "123456").Should().Be(PosApiService.HashCode("A", "123456"));
        PosApiService.HashCode("A", "123456").Should().NotBe(PosApiService.HashCode("B", "123456"));
        PosApiService.HashCode("A", "123456").Should().NotBe(PosApiService.HashCode("A", "123457"));
    }
}
