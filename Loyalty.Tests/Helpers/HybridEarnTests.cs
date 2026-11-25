using FluentAssertions;
using Loyalty.Business.Dtos.Post.Main;
using Loyalty.Business.Helpers;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.Business.Services.Implementations.Main;
using Loyalty.DataAccess.Entities.Main;
using Loyalty.DataAccess.Enums;

namespace Loyalty.Tests.Helpers;

/// <summary>
/// "Cashback + Möhür" kartı (PAUL mexanikası): bir sifarişdə möhür məhsullarına möhür, qalanlarına faiz;
/// ilk sifarişdə cəmi 10% (möhürsüz); bonussuz ödəniş / endirim növləri; möhür sayğacı; kartda göstəriş.
/// </summary>
public class HybridEarnTests
{
    private const string Cappuccino = "c0ffee00-0000-0000-0000-000000000001";
    private const string Latte = "c0ffee00-0000-0000-0000-000000000002";
    private const string Croissant = "f00d0000-0000-0000-0000-000000000001";
    private const string Sandwich = "f00d0000-0000-0000-0000-000000000002";

    private const decimal CashbackPercent = 3m;
    private const decimal WelcomePercent = 10m;

    /// <summary>Coffee Stamp siyahısı: hər kofe 1 möhür.</summary>
    private static readonly EarnRuleMap StampRules = EarnRuleMap.Build(new[]
    {
        new PosProductEarnRule { Id = 1, Kind = PosEarnExclusionKind.Product, ExternalProductId = Cappuccino, Code = "16004", StepsPerUnit = 1 },
        new PosProductEarnRule { Id = 2, Kind = PosEarnExclusionKind.Product, ExternalProductId = Latte, Code = "16011", StepsPerUnit = 1 }
    }, programId: 7, nomenclature: null);

    private static EarnLine Line(string productId, decimal sum, decimal amount = 1m, string? code = null)
        => new(productId, code, null, productId, amount, sum);

    private sealed record Outcome(int Steps, decimal Cashback, decimal Welcome, decimal CashbackBase)
    {
        public decimal TotalMoney => Cashback + Welcome;
    }

    /// <summary>Sifarişin hesabı — ProcessIikoOrderClosedAsync-dəki ardıcıllıqla (eyni pure funksiyalar).</summary>
    private static Outcome Order(
        IReadOnlyList<EarnLine> lines,
        bool welcomePending = false,
        decimal walletPaid = 0m,
        IReadOnlyList<EarnItemDiscount>? itemDiscounts = null,
        Func<EarnLine, bool>? isGift = null,
        EarnExclusionMap? exclusions = null)
    {
        var map = exclusions ?? EarnExclusionMap.Empty;
        var discounts = itemDiscounts ?? Array.Empty<EarnItemDiscount>();
        var total = lines.Sum(l => l.Sum) - discounts.Sum(d => d.DiscountSum);

        var plain = EarnExclusionMath.Compute(lines, discounts, total, walletPaid, false, map);
        var ruleEarn = EarnExclusionMath.ApplyEarnRules(lines, StampRules.Lookup, isGift ?? (_ => false), map);
        var split = HybridEarn.Split(lines, discounts, total, walletPaid, map, ruleEarn, plain, welcomePending);

        var cashback = split.Base.CashbackBase * CashbackPercent / 100m + split.RulePoints;
        var welcome = welcomePending
            ? WelcomeBonusService.CalculateFirstPurchaseBonus(WelcomeBonusType.Percent, WelcomePercent, null,
                CardTemplateType.PointsBased, split.Base.CashbackBase, cashback)
            : 0m;
        return new Outcome(split.Steps, cashback, Math.Max(0m, welcome), split.Base.CashbackBase);
    }

    // ───────── Müqavilənin UAT ssenariləri ─────────

    [Fact]
    public void CoffeeAndCroissant_StampForCoffee_CashbackForCroissantOnly()
    {
        var r = Order(new[] { Line(Cappuccino, 4m), Line(Croissant, 5m) });

        r.Steps.Should().Be(1);
        r.CashbackBase.Should().Be(5m);        // kofe bazadan çıxır
        r.Cashback.Should().Be(0.15m);         // kruasanın 3%-i
    }

    [Fact]
    public void FirstPurchase_CroissantOnly_GetsTenPercentInTotal()
    {
        var r = Order(new[] { Line(Croissant, 5m) }, welcomePending: true);

        r.Steps.Should().Be(0);
        r.TotalMoney.Should().Be(0.50m);       // 3% + 7% əlavə = cəmi 10% (3% + 10% toplanmır)
    }

    [Fact]
    public void FirstPurchase_CoffeeAndCroissant_NoStamps_TenPercentOnEverything()
    {
        var r = Order(new[] { Line(Cappuccino, 4m), Line(Croissant, 5m) }, welcomePending: true);

        r.Steps.Should().Be(0);                // möhürlər ikinci alışdan başlayır
        r.CashbackBase.Should().Be(9m);        // kofe də bazadadır
        r.TotalMoney.Should().Be(0.90m);
    }

    [Fact]
    public void FirstPurchase_CoffeeOnly_NoStamp_WelcomeBonusGranted()
    {
        var r = Order(new[] { Line(Cappuccino, 4m) }, welcomePending: true);

        r.Steps.Should().Be(0);
        r.TotalMoney.Should().Be(0.40m);
    }

    [Fact]
    public void CoffeeOnly_AfterFirstPurchase_StampAndNoCashback()
    {
        var r = Order(new[] { Line(Cappuccino, 4m) });

        r.Steps.Should().Be(1);
        r.Cashback.Should().Be(0m);
    }

    [Fact]
    public void SeveralCoffees_OneStampPerUnit()
    {
        var r = Order(new[] { Line(Cappuccino, 8m, amount: 2m), Line(Latte, 5m), Line(Sandwich, 10m) });

        r.Steps.Should().Be(3);
        r.Cashback.Should().Be(0.30m);         // yalnız sendviç
    }

    [Fact]
    public void FreeCoffee_EarnsNeitherStampNorCashback()
    {
        // 11-ci kofe: sətir tam endirimlə gəlir və hədiyyə kimi tanınır
        var lines = new[] { Line(Cappuccino, 4m), Line(Croissant, 5m) };
        var r = Order(lines,
            itemDiscounts: new[] { new EarnItemDiscount(Cappuccino, 4m) },
            isGift: l => l.ProductId == Cappuccino);

        r.Steps.Should().Be(0);
        r.Cashback.Should().Be(0.15m);         // yalnız ödənilmiş kruasan
    }

    [Fact]
    public void StampProductMatchedByPosCode_WhenOrderLineHasNoGuidMatch()
    {
        var r = Order(new[] { Line("some-other-guid", 4m, code: "16004"), Line(Croissant, 5m) });

        r.Steps.Should().Be(1);
        r.CashbackBase.Should().Be(5m);
    }

    [Fact]
    public void BalancePaidPart_ReducesCashbackBaseProportionally()
    {
        // 9 ₼ sifariş, 4.5 ₼ balansla ödənib: uyğun hissə 5 ₼-dan yarısı
        var r = Order(new[] { Line(Cappuccino, 4m), Line(Croissant, 5m) }, walletPaid: 4.5m);

        r.Steps.Should().Be(1);
        r.CashbackBase.Should().Be(2.5m);
    }

    [Fact]
    public void ExcludedProduct_StillExcluded_NextToStampProducts()
    {
        var map = EarnExclusionMap.Build(new[]
        {
            new EarnExclusionRule(PosEarnExclusionKind.Product, Sandwich, null, "Sendviç", true, true)
        }, null);

        var r = Order(new[] { Line(Cappuccino, 4m), Line(Croissant, 5m), Line(Sandwich, 10m) }, exclusions: map);

        r.Steps.Should().Be(1);
        r.CashbackBase.Should().Be(5m);        // kofe (möhür) və sendviç (bonussuz) çıxılıb
    }

    [Fact]
    public void OrderWithoutStampProducts_IsPlainCashback()
    {
        var r = Order(new[] { Line(Croissant, 5m), Line(Sandwich, 10m) });

        r.Steps.Should().Be(0);
        r.Cashback.Should().Be(0.45m);
    }

    // ───────── Bonussuz sifariş (faktura, imzalı qəbz, əməkdaş kartı) ─────────

    private static readonly List<PosEarnBlockRule> BlockRules = new()
    {
        new() { Kind = PosEarnBlockKind.PaymentType, ExternalId = "pay-invoice", Name = "Faktura" },
        new() { Kind = PosEarnBlockKind.PaymentType, ExternalId = "", Name = "İmzalı qəbz" },
        new() { Kind = PosEarnBlockKind.DiscountType, ExternalId = "disc-staff", Name = "Əməkdaş kartı" }
    };

    [Fact]
    public void CashOrCardPayment_IsNotBlocked()
    {
        var payments = new List<IikoOrderPayment>
        {
            new() { PaymentTypeId = "pay-cash", PaymentTypeName = "Cash", Sum = 5m },
            new() { PaymentTypeId = "pay-card", PaymentTypeName = "Card", Sum = 4m }
        };
        PosPaymentRules.BlockedByRules(payments, null, BlockRules).Should().BeNull();
    }

    [Fact]
    public void InvoicePayment_BlocksWholeOrder_EvenWhenMixedWithCash()
    {
        var payments = new List<IikoOrderPayment>
        {
            new() { PaymentTypeId = "pay-cash", PaymentTypeName = "Cash", Sum = 5m },
            new() { PaymentTypeId = "PAY-INVOICE", PaymentTypeName = "Invoice", Sum = 4m }
        };
        PosPaymentRules.BlockedByRules(payments, null, BlockRules).Should().Contain("Faktura");
    }

    [Fact]
    public void RuleWithoutId_MatchesByExactName()
    {
        var signed = new List<IikoOrderPayment> { new() { PaymentTypeId = "x1", PaymentTypeName = " imzalı qəbz ", Sum = 9m } };
        var other = new List<IikoOrderPayment> { new() { PaymentTypeId = "x2", PaymentTypeName = "İmzalı qəbz 2", Sum = 9m } };

        PosPaymentRules.BlockedByRules(signed, null, BlockRules).Should().NotBeNull();
        PosPaymentRules.BlockedByRules(other, null, BlockRules).Should().BeNull();
    }

    [Fact]
    public void StaffDiscount_BlocksOrder()
    {
        var payments = new List<IikoOrderPayment> { new() { PaymentTypeId = "pay-cash", Sum = 2m } };
        var discounts = new List<IikoOrderDiscount> { new() { DiscountTypeId = "disc-staff", DiscountTypeName = "iiko Office", DiscountSum = 3m } };

        PosPaymentRules.BlockedByRules(payments, discounts, BlockRules).Should().Contain("Əməkdaş kartı");
    }

    [Fact]
    public void WalletPaymentAndZeroSum_AreNotChecked()
    {
        var payments = new List<IikoOrderPayment>
        {
            new() { PaymentTypeId = "pay-invoice", Sum = 5m, Credential = "101211" }, // Walvero cüzdanı
            new() { PaymentTypeId = "pay-invoice", Sum = 0m }
        };
        PosPaymentRules.BlockedByRules(payments, null, BlockRules).Should().BeNull();
    }

    [Fact]
    public void NoRules_NothingBlocked()
    {
        var payments = new List<IikoOrderPayment> { new() { PaymentTypeId = "pay-invoice", Sum = 5m } };
        PosPaymentRules.BlockedByRules(payments, null, new List<PosEarnBlockRule>()).Should().BeNull();
        PosPaymentRules.BlockedByRules(payments, null, null).Should().BeNull();
    }

    // ───────── Möhür sayğacı (pul balansından asılı deyil) ─────────

    private static LoyaltyCard Card(decimal money = 12.5m, int steps = 0, int cycles = 0)
        => new() { CurrentPoints = money, CurrentSteps = steps, CompletedCycles = cycles };

    [Fact]
    public void AddingStamps_RollsCycles_AndLeavesMoneyUntouched()
    {
        var card = Card(steps: 8);

        StampMath.Add(card, 10, 3);

        card.CompletedCycles.Should().Be(1);
        card.CurrentSteps.Should().Be(1);
        card.CurrentPoints.Should().Be(12.5m);
        StampMath.Total(card, 10).Should().Be(11);
    }

    [Fact]
    public void ReturningAnOrder_TakesStampsBack_AcrossACycleBoundary()
    {
        var card = Card(steps: 3, cycles: 1); // 13 möhür

        StampMath.Add(card, 10, -4);

        card.CompletedCycles.Should().Be(0);
        card.CurrentSteps.Should().Be(9);
        card.CurrentPoints.Should().Be(12.5m);
    }

    [Fact]
    public void StampsNeverGoNegative()
    {
        var card = Card(steps: 2);

        StampMath.Add(card, 10, -5);

        card.CompletedCycles.Should().Be(0);
        card.CurrentSteps.Should().Be(0);
    }

    [Fact]
    public void FreeReward_ConsumesOneCycle_KeepsProgressAndMoney()
    {
        var card = Card(steps: 4, cycles: 1);

        StampMath.ConsumeCycles(card, 1).Should().Be(1);

        card.CompletedCycles.Should().Be(0);
        card.CurrentSteps.Should().Be(4);
        card.CurrentPoints.Should().Be(12.5m);
    }

    [Fact]
    public void FreeReward_WithoutCompletedCycle_ConsumesNothing()
    {
        var card = Card(steps: 9);

        StampMath.ConsumeCycles(card, 1).Should().Be(0);
        card.CurrentSteps.Should().Be(9);
    }

    [Fact]
    public void ReversingAFreeReward_GivesTheCycleBack()
    {
        var card = Card(steps: 4, cycles: 0);

        StampMath.Add(card, 10, 10); // hədiyyə sətri −10 idi → geri +10

        card.CompletedCycles.Should().Be(1);
        card.CurrentSteps.Should().Be(4);
    }

    // ───────── Template və kartda göstəriş ─────────

    [Fact]
    public void HasSeparateStamps_OnlyForPointsOrTierTemplates()
    {
        new CardTemplate { TemplateType = CardTemplateType.PointsBased, StampsWithCashback = true }.HasSeparateStamps.Should().BeTrue();
        new CardTemplate { TemplateType = CardTemplateType.TierBased, StampsWithCashback = true }.HasSeparateStamps.Should().BeTrue();
        new CardTemplate { TemplateType = CardTemplateType.PointsBased }.HasSeparateStamps.Should().BeFalse();
        new CardTemplate { TemplateType = CardTemplateType.ProgressBased, StampsWithCashback = true }.HasSeparateStamps.Should().BeFalse();
    }

    private static CardTemplateSnapshot Hybrid(decimal? multiplier = null, string? unit = null) => new()
    {
        TemplateType = CardTemplateType.PointsBased, SeparateStamps = true, Currency = "AZN", BronzePercent = 3,
        TotalSteps = 10, FreeRewardLabel = "Pulsuz kofe", RewardDescription = "10 kofe = 1 pulsuz",
        Design = new CardDesignSettings { BalanceMultiplier = multiplier, BalanceUnit = unit }
    };

    [Fact]
    public void HybridCard_ShowsBalanceAndStampsTogether_ByDefault()
    {
        var fields = CardFieldCatalog.Effective(null, CardTemplateType.PointsBased, out _, separateStamps: true);

        foreach (var id in new[] { CardFieldCatalog.Balance, CardFieldCatalog.Stamps, CardFieldCatalog.FreeReward, CardFieldCatalog.Cashback })
            CardFieldCatalog.IsVisible(fields, id).Should().BeTrue(id);
    }

    [Fact]
    public void PlainCashbackCard_HasNoStampFields()
    {
        var saved = new List<CardFieldSetting> { new() { Id = CardFieldCatalog.Stamps, Slot = CardFieldSlot.Secondary, Order = 1 } };
        var fields = CardFieldCatalog.Effective(saved, CardTemplateType.PointsBased, out _);

        CardFieldCatalog.IsVisible(fields, CardFieldCatalog.Stamps).Should().BeFalse();
        CardFieldCatalog.IsApplicable(CardFieldCatalog.FreeReward, CardTemplateType.PointsBased).Should().BeFalse();
    }

    [Fact]
    public void HybridValues_StampProgressAndFreeRewards()
    {
        var values = CardFieldCatalog.BuildValues(Hybrid(), "Ad Soyad", "123", 0.15m, 3, 1, 0.15m, null, CardPlatform.Google);

        values[CardFieldCatalog.Stamps].Value.Should().Be("3/10");
        values[CardFieldCatalog.FreeReward].Value.Should().Be("1");
        values[CardFieldCatalog.FreeReward].DefaultLabel.Should().Be("Pulsuz kofe");
        values[CardFieldCatalog.Cashback].Value.Should().Be("3%");
    }

    [Fact]
    public void BalanceMultiplier_ShowsStoredManatAsPoints()
    {
        var s = Hybrid(multiplier: 1000m, unit: "xal");

        CardFieldCatalog.DisplayAmount(0.15m, s).Should().Be(150m);
        CardFieldCatalog.FormatAmount(0.15m, s).Should().Be("150");       // 5 ₼ alışın 3%-i = 150 xal
        CardFieldCatalog.FormatAmount(1.005m, s).Should().Be("1005");
        CardFieldCatalog.BuildValues(s, "Ad", "1", 0.15m, 0, 0, 0m, null, CardPlatform.Apple)[CardFieldCatalog.Balance]
            .Value.Should().Be("150 xal");
    }

    [Fact]
    public void WithoutMultiplier_BalanceIsUnchanged()
    {
        var s = Hybrid();

        CardFieldCatalog.DisplayAmount(0.15m, s).Should().Be(0.15m);
        CardFieldCatalog.FormatAmount(0.15m, s).Should().Be("0.15");
    }

    [Fact]
    public void BalanceMultiplier_ZeroOrOne_MeansNone()
    {
        var d = new CardDesignSettings();
        d.ApplyBalance(null, null, null, null, 1000m);
        d.EffectiveBalanceMultiplier.Should().Be(1000m);

        d.ApplyBalance(null, null, null, null, 1m);
        d.BalanceMultiplier.Should().BeNull();
        d.EffectiveBalanceMultiplier.Should().Be(1m);

        d.ApplyBalance(null, null, null, null, 1000m);
        d.ApplyBalance(null, null, null, null, null);   // null = toxunma
        d.EffectiveBalanceMultiplier.Should().Be(1000m);
    }
}
