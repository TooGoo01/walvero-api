using FluentAssertions;
using Loyalty.Business.Helpers;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Enums;

namespace Loyalty.Tests.Helpers;

/// <summary>Kassa → Walvero idxal planı (pims: keşbek 5% + ambassador say ödənişi) və sinxron vəziyyəti.</summary>
public class IikoImportPlannerTests
{
    private const string CashbackWallet = "d0b10000-8bc3-62f6-adf1-08df1ee98316";
    private const string AmbassadorWallet = "7dd50000-64fa-c2b3-6e83-08df2c4fda0c";
    private const string AmbassadorCategory = "69a52f99-ea91-456c-89f5-d2effbc28159";
    private const string CashbackProgramId = "11111111-1111-1111-1111-111111111111";
    private const string AmbassadorProgramId = "22222222-2222-2222-2222-222222222222";

    private static IikoCampaignSummary Cashback5() => new()
    {
        Id = "c-cashback", Name = "Пополнение", IsActive = true, Kind = IikoRuleParser.KindCashbackPercent,
        KindLabel = "Keşbek %", Percent = 5, AllProducts = true, WalletIds = new() { CashbackWallet }
    };

    private static IikoCampaignSummary AmbassadorPayment() => new()
    {
        Id = "c-amb", Name = "Ambassador ödəniş", IsActive = true, Kind = IikoRuleParser.KindPayment, KindLabel = "Balansla ödəniş",
        WalletIds = new() { AmbassadorWallet },
        Payment = new IikoPaymentSpec(AmbassadorWallet, 1, 1, null, new() { new IikoProductMask("Food And Beverage", 3, null) }),
        GuestCategoryIds = new() { AmbassadorCategory }
    };

    private static List<IikoCatalogProgramDto> PimsCatalog() => new()
    {
        new() { Id = CashbackProgramId, Name = "Cashback", IsActive = true, WalletId = CashbackWallet, Campaigns = new() { Cashback5() } },
        new() { Id = AmbassadorProgramId, Name = "Ambassador", IsActive = true, WalletId = AmbassadorWallet, Campaigns = new() { AmbassadorPayment() } },
    };

    private static WalveroPosState PimsToday() => new()
    {
        TenantId = 56,
        AmbassadorsEnabled = true,
        IntegrationProgramId = 52,
        Programs = new()
        {
            new WalveroProgramState { Id = 52, Name = "Pims Loyalty", Audience = ProgramAudience.Public, TemplateType = CardTemplateType.PointsBased,
                PosEarnSource = PosEarnSource.Legacy, BronzePercent = 5, Currency = "AZN" }
        }
    };

    [Fact]
    public void Pims_ProposesCashbackMirrorAndNewAmbassadorProgram()
    {
        var proposals = IikoImportPlanner.Plan(PimsCatalog(), PimsToday());

        var cashback = proposals.Single(p => p.Key == "cashback:c-cashback:pos");
        cashback.Group.Should().Be("cashback:c-cashback");
        cashback.Applicable.Should().BeTrue();
        cashback.SelectedByDefault.Should().BeFalse(); // rejim şüurlu seçilir, köhnə rejim default qalır
        cashback.Changes.Should().Contain(c => c.ProgramId == 52 && c.Field == "PosEarnSource" && c.To == "PosMirror");
        cashback.Changes.Should().Contain(c => c.Field == "PosWalletId" && c.To == CashbackWallet);
        cashback.Changes.Should().Contain(c => c.Field == "PosExternalProgramId" && c.To == CashbackProgramId);
        cashback.Changes.Should().NotContain(c => c.Field == "BronzePercent"); // artıq 5%

        var amb = proposals.Single(p => p.Kind == IikoImportPlanner.KindUnitPayment);
        amb.Applicable.Should().BeTrue();
        amb.Warning.Should().BeNull();
        amb.Changes.Should().Contain(c => c.Target == IikoImportPlanner.TargetNewAmbassadorProgram && c.Field == "PosWalletId" && c.To == AmbassadorWallet);
        amb.Changes.Should().Contain(c => c.Target == IikoImportPlanner.TargetIntegration && c.To == AmbassadorCategory);
    }

    [Fact]
    public void AlreadyConfigured_IsIdempotent_NothingApplicable()
    {
        var state = PimsToday();
        state.AmbassadorCategoryId = AmbassadorCategory;
        state.Programs[0].PosEarnSource = PosEarnSource.PosMirror;
        state.Programs[0].PosWalletId = CashbackWallet;
        state.Programs[0].PosExternalProgramId = CashbackProgramId;
        state.Programs.Add(new WalveroProgramState
        {
            Id = 60, Name = "Ambassador", Audience = ProgramAudience.Ambassador, TemplateType = CardTemplateType.PointsBased,
            PosEarnSource = PosEarnSource.PosMirror, PosWalletId = AmbassadorWallet, PosExternalProgramId = AmbassadorProgramId, Currency = "məhsul"
        });

        var proposals = IikoImportPlanner.Plan(PimsCatalog(), state);
        proposals.Single(p => p.Key == "cashback:c-cashback:pos").AlreadyApplied.Should().BeTrue();
        proposals.Single(p => p.Kind == IikoImportPlanner.KindUnitPayment).AlreadyApplied.Should().BeTrue();
        // Rejimi dəyişmək üçün digər variant hələ seçilə bilər, amma default seçilmir
        var walvero = proposals.Single(p => p.Key == "cashback:c-cashback:walvero");
        walvero.Applicable.Should().BeTrue();
        walvero.SelectedByDefault.Should().BeFalse();
        walvero.Changes.Should().ContainSingle().Which.To.Should().Be("WalveroRules");
    }

    [Fact]
    public void Cashback_OffersBothVariants_WalveroWarnsToDisablePosCampaign()
    {
        var proposals = IikoImportPlanner.Plan(PimsCatalog(), PimsToday());
        var variants = proposals.Where(p => p.Group == "cashback:c-cashback").ToList();
        variants.Select(v => v.Key).Should().BeEquivalentTo("cashback:c-cashback:pos", "cashback:c-cashback:walvero");

        var walvero = variants.Single(v => v.Key.EndsWith(":walvero"));
        walvero.Applicable.Should().BeTrue();
        walvero.SelectedByDefault.Should().BeFalse();
        walvero.Warning.Should().Contain("Пополнение").And.Contain("söndürün");
        walvero.Changes.Should().Contain(c => c.ProgramId == 52 && c.Field == "PosEarnSource" && c.To == "WalveroRules");
        walvero.Changes.Should().Contain(c => c.Field == "PosWalletId" && c.To == CashbackWallet);
    }

    [Fact]
    public void Cashback_WalveroAlreadyApplied_PosVariantNotDefault()
    {
        var state = PimsToday();
        state.Programs[0].PosEarnSource = PosEarnSource.WalveroRules;
        state.Programs[0].PosWalletId = CashbackWallet;
        state.Programs[0].PosExternalProgramId = CashbackProgramId;
        var proposals = IikoImportPlanner.Plan(PimsCatalog(), state);
        proposals.Single(p => p.Key == "cashback:c-cashback:walvero").AlreadyApplied.Should().BeTrue();
        var pos = proposals.Single(p => p.Key == "cashback:c-cashback:pos");
        pos.Applicable.Should().BeTrue();
        pos.SelectedByDefault.Should().BeFalse(); // rejim özbaşına güzgüyə qayıtmasın
    }

    [Fact]
    public void Cashback_SecondFullCampaign_BothVariantsBlocked()
    {
        var catalog = PimsCatalog();
        var extra = Cashback5();
        extra.Id = "c-cashback-2";
        catalog[0].Campaigns.Add(extra);
        var proposals = IikoImportPlanner.Plan(catalog, PimsToday());
        proposals.Where(p => p.Group == "cashback:c-cashback-2").Should().HaveCount(2)
            .And.OnlyContain(p => !p.Applicable && p.Warning != null);
    }

    [Fact]
    public void Status_WalveroRulesWithActivePosCashback_Warns()
    {
        var state = PimsToday();
        state.Programs[0].PosEarnSource = PosEarnSource.WalveroRules;
        state.Programs[0].PosWalletId = CashbackWallet;
        var catalog = new IikoCatalogDto { Programs = PimsCatalog(), Wallets = IikoCatalogMerge.Wallets(PimsCatalog()) };
        IikoImportPlanner.Status(catalog, state)
            .Should().Contain(i => i.Level == "warn" && i.Text.Contains("Walvero hesablayır") && i.Text.Contains("Пополнение"));
    }

    [Fact]
    public void Status_PosMirror_NoDoubleCountWarning()
    {
        var state = PimsToday();
        state.Programs[0].PosEarnSource = PosEarnSource.PosMirror;
        state.Programs[0].PosWalletId = CashbackWallet;
        var catalog = new IikoCatalogDto { Programs = PimsCatalog(), Wallets = IikoCatalogMerge.Wallets(PimsCatalog()) };
        IikoImportPlanner.Status(catalog, state)
            .Should().NotContain(i => i.Area == "program" && i.Level == "warn");
    }

    [Fact]
    public void ExistingStampAmbassadorProgram_WarnsAndNoCurrencyChange()
    {
        var state = PimsToday();
        state.Programs.Add(new WalveroProgramState { Id = 60, Name = "Ambassador", Audience = ProgramAudience.Ambassador, TemplateType = CardTemplateType.ProgressBased });
        var amb = IikoImportPlanner.Plan(PimsCatalog(), state).Single(p => p.Kind == IikoImportPlanner.KindUnitPayment);
        amb.Warning.Should().Contain("möhür kartıdır");
        amb.SelectedByDefault.Should().BeFalse();
        amb.Changes.Should().NotContain(c => c.Field == "Currency");
    }

    [Fact]
    public void AmbassadorsDisabled_WarnsButStillApplicable()
    {
        var state = PimsToday();
        state.AmbassadorsEnabled = false;
        var amb = IikoImportPlanner.Plan(PimsCatalog(), state).Single(p => p.Kind == IikoImportPlanner.KindUnitPayment);
        amb.Applicable.Should().BeTrue();
        amb.SelectedByDefault.Should().BeFalse();
        amb.Warning.Should().Contain("söndürülüb");
    }

    [Fact]
    public void ProductScopedAndUnsupported_AreInformational()
    {
        var catalog = new List<IikoCatalogProgramDto>
        {
            new()
            {
                Id = CashbackProgramId, Name = "Cashback", IsActive = true, WalletId = CashbackWallet,
                Campaigns = new()
                {
                    new() { Id = "c1", Name = "Şokolad 10%", IsActive = true, Kind = IikoRuleParser.KindCashbackPercent, KindLabel = "Keşbek %", Percent = 10, AllProducts = false },
                    new() { Id = "c2", Name = "Overdraft", IsActive = true, Kind = IikoRuleParser.KindOther, KindLabel = "Overdraft Action" },
                    new() { Id = "c3", Name = "Köhnə", IsActive = false, Kind = IikoRuleParser.KindCashbackPercent, AllProducts = true, Percent = 3 },
                }
            }
        };
        var proposals = IikoImportPlanner.Plan(catalog, PimsToday());
        proposals.Should().HaveCount(2); // passiv kampaniya keçilir
        proposals.Single(p => p.Key == "info:c1").Applicable.Should().BeFalse();
        proposals.Single(p => p.Key == "unsupported:c2").Kind.Should().Be(IikoImportPlanner.KindUnsupported);
    }

    [Fact]
    public void Status_FlagsLegacyDoubleCountAndUnlinkedWallets()
    {
        var catalog = new IikoCatalogDto
        {
            Programs = PimsCatalog(),
            Wallets = IikoCatalogMerge.Wallets(PimsCatalog()),
            GuestCategories = new() { new() { Id = AmbassadorCategory, Name = "Ambassador", IsActive = true } },
            Nomenclature = null
        };
        var items = IikoImportPlanner.Status(catalog, PimsToday());

        items.Should().Contain(i => i.Level == "info" && i.Area == "program" && i.Text.Contains("köhnə rejim"));
        items.Should().NotContain(i => i.Level == "warn" && i.Area == "program");
        items.Count(i => i.Area == "wallet" && i.Text.Contains("bağlanmayıb")).Should().Be(2);
        items.Should().Contain(i => i.Area == "nomenclature" && i.Level == "warn");
    }

    // ───────────── PAUL: "Cashback + Möhür" kartı, kassada iki cüzdan (Cashback + Coffee Stamp) ─────────────
    private const string PaulCashbackWallet = "e57e0000-26fe-9611-5eeb-08df4fc8e996";
    private const string PaulStampWallet = "e57e0000-26fe-9611-c1be-08df4fc8ffd0";
    private const string PaulCashbackProgramId = "e57e0000-26fe-9611-47b4-08df4fc8e995";
    private const string PaulStampProgramId = "e57e0000-26fe-9611-07ea-08df4fc8ffd0";

    private static List<IikoCatalogProgramDto> PaulCatalog() => new()
    {
        new()
        {
            Id = PaulCashbackProgramId, Name = "PAUL Cashback", IsActive = true, WalletId = PaulCashbackWallet,
            Campaigns = new()
            {
                new() { Id = "c-welcome", Name = "Welcome Bonus 10%", IsActive = true, Kind = IikoRuleParser.KindCashbackPercent, KindLabel = "Keşbek", Percent = 10, AllProducts = true, WalletIds = new() { PaulCashbackWallet } }
            }
        },
        new()
        {
            Id = PaulStampProgramId, Name = "PAUL Coffee Stamp", IsActive = true, WalletId = PaulStampWallet,
            Campaigns = new()
            {
                // Free 11th coffee: 10 vahid/hədiyyə, qonaq kateqoriyası şərti yoxdur — hər müştəri
                new() { Id = "c-free11", Name = "Free 11th coffee", IsActive = true, Kind = IikoRuleParser.KindPayment, KindLabel = "Say ilə ödəniş",
                        WalletIds = new() { PaulStampWallet }, Payment = new IikoPaymentSpec(PaulStampWallet, 10, 1, null, new()) }
            }
        }
    };

    private static WalveroPosState PaulToday(PosEarnSource source = PosEarnSource.Legacy) => new()
    {
        TenantId = 61,
        IntegrationProgramId = 61,
        Programs = new()
        {
            new WalveroProgramState { Id = 61, Name = "Paul Keşbek", Audience = ProgramAudience.Public, TemplateType = CardTemplateType.PointsBased,
                HasSeparateStamps = true, TotalSteps = 10, PosEarnSource = source, BronzePercent = 3, Currency = "AZN" }
        }
    };

    [Fact]
    public void Paul_HybridCard_UnitPaymentBecomesStampMirror_NotAmbassador()
    {
        var proposals = IikoImportPlanner.Plan(PaulCatalog(), PaulToday());

        proposals.Should().NotContain(p => p.Kind == IikoImportPlanner.KindUnitPayment);
        var stamp = proposals.Single(p => p.Kind == IikoImportPlanner.KindStampMirror);
        stamp.Applicable.Should().BeTrue();
        stamp.Warning.Should().BeNull();
        stamp.SelectedByDefault.Should().BeTrue();
        stamp.Changes.Should().BeEquivalentTo(new[]
        {
            new IikoImportChangeDto(IikoImportPlanner.TargetProgram, 61, "Paul Keşbek", "PosStampWalletId", null, PaulStampWallet),
            new IikoImportChangeDto(IikoImportPlanner.TargetProgram, 61, "Paul Keşbek", "PosStampExternalProgramId", null, PaulStampProgramId),
        });
        // Keşbek təklifi həmişəki kimi iki variantla qalır
        proposals.Where(p => p.Kind == IikoImportPlanner.KindCashback).Should().HaveCount(2);
    }

    [Fact]
    public void Paul_StampMirror_AlreadyApplied_IsIdempotent()
    {
        var state = PaulToday(PosEarnSource.PosMirror);
        state.Programs[0].PosStampWalletId = PaulStampWallet;
        state.Programs[0].PosStampExternalProgramId = PaulStampProgramId;
        var stamp = IikoImportPlanner.Plan(PaulCatalog(), state).Single(p => p.Kind == IikoImportPlanner.KindStampMirror);
        stamp.AlreadyApplied.Should().BeTrue();
        stamp.Applicable.Should().BeFalse();
    }

    [Fact]
    public void Paul_StampMirror_WarnsOnWalveroRulesAndStepMismatch()
    {
        var state = PaulToday(PosEarnSource.WalveroRules);
        state.Programs[0].TotalSteps = 8;
        var stamp = IikoImportPlanner.Plan(PaulCatalog(), state).Single(p => p.Kind == IikoImportPlanner.KindStampMirror);
        stamp.Applicable.Should().BeTrue();
        stamp.SelectedByDefault.Should().BeFalse();
        stamp.Warning.Should().Contain("Walvero hesablayır").And.Contain("8 möhür").And.Contain("10 vahid");
    }

    [Fact]
    public void NonHybridCard_UnitPaymentWithoutCategory_StaysAmbassadorFlow()
    {
        var state = PaulToday();
        state.Programs[0].HasSeparateStamps = false;
        var proposals = IikoImportPlanner.Plan(PaulCatalog(), state);
        proposals.Should().NotContain(p => p.Kind == IikoImportPlanner.KindStampMirror);
        proposals.Should().ContainSingle(p => p.Kind == IikoImportPlanner.KindUnitPayment);
    }

    [Fact]
    public void Status_Paul_StampWalletLinked_OkAndNoWarning()
    {
        var state = PaulToday(PosEarnSource.PosMirror);
        state.Programs[0].PosWalletId = PaulCashbackWallet;
        state.Programs[0].PosStampWalletId = PaulStampWallet;
        var catalog = new IikoCatalogDto { Programs = PaulCatalog(), Wallets = IikoCatalogMerge.Wallets(PaulCatalog()) };
        var items = IikoImportPlanner.Status(catalog, state);

        items.Should().Contain(i => i.Level == "ok" && i.Area == "wallet" && i.Text.Contains("PAUL Coffee Stamp") && i.Text.Contains("(möhür)"));
        items.Should().NotContain(i => i.Area == "wallet" && i.Text.Contains("bağlanmayıb"));
        items.Should().NotContain(i => i.Area == "program" && i.Level != "ok");
    }

    [Fact]
    public void Status_Paul_PosMirrorWithoutStampWallet_Warns()
    {
        var state = PaulToday(PosEarnSource.PosMirror);
        state.Programs[0].PosWalletId = PaulCashbackWallet;
        var catalog = new IikoCatalogDto { Programs = PaulCatalog(), Wallets = IikoCatalogMerge.Wallets(PaulCatalog()) };
        IikoImportPlanner.Status(catalog, state)
            .Should().Contain(i => i.Level == "warn" && i.Area == "program" && i.Text.Contains("möhür cüzdanı seçilməyib"));
    }

    [Fact]
    public void Status_StampWalletMissingInCatalog_IsError()
    {
        var state = PaulToday(PosEarnSource.PosMirror);
        state.Programs[0].PosWalletId = PaulCashbackWallet;
        state.Programs[0].PosStampWalletId = "99999999-9999-9999-9999-999999999999";
        var catalog = new IikoCatalogDto { Programs = PaulCatalog(), Wallets = IikoCatalogMerge.Wallets(PaulCatalog()) };
        IikoImportPlanner.Status(catalog, state)
            .Should().Contain(i => i.Level == "error" && i.Text.Contains("möhür cüzdanı kassada tapılmadı"));
    }

    [Fact]
    public void Status_ProgramWalletMissingInCatalog_IsError()
    {
        var state = PimsToday();
        state.Programs[0].PosWalletId = "99999999-9999-9999-9999-999999999999";
        var catalog = new IikoCatalogDto { Programs = PimsCatalog(), Wallets = IikoCatalogMerge.Wallets(PimsCatalog()) };
        IikoImportPlanner.Status(catalog, state).Should().Contain(i => i.Level == "error" && i.Text.Contains("tapılmadı"));
    }
}
