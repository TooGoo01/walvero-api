using FluentAssertions;
using Loyalty.Business.Helpers;

namespace Loyalty.Tests.Helpers;

/// <summary>iiko cüzdan seçimi — pims: Cashback + Ambassador cüzdanı; proqramın cüzdanı başqasına düşməməlidir.</summary>
public class IikoWalletSelectionTests
{
    private static readonly Guid Cashback = Guid.Parse("d0b10000-8bc3-62f6-adf1-08df1ee98316");
    private static readonly Guid Ambassador = Guid.Parse("7dd50000-64fa-c2b3-6e83-08df2c4fda0c");

    private static readonly List<(Guid Id, decimal Balance)> Both = new() { (Cashback, 11.05m), (Ambassador, 3m) };

    [Fact]
    public void NoPreferred_FirstWallet_TodayBehaviour()
    {
        var r = IikoWalletSelection.Pick(Both, null);
        r.Outcome.Should().Be(IikoWalletSelection.Outcome.Found);
        r.WalletId.Should().Be(Cashback);
        r.Balance.Should().Be(11.05m);
    }

    [Fact]
    public void Preferred_PicksThatWallet_NotFirst()
    {
        var r = IikoWalletSelection.Pick(Both, Ambassador.ToString().ToUpperInvariant());
        r.Outcome.Should().Be(IikoWalletSelection.Outcome.Found);
        r.WalletId.Should().Be(Ambassador);
        r.Balance.Should().Be(3m);
    }

    [Fact]
    public void PreferredMissing_DoesNotFallBackToOtherWallet()
    {
        var r = IikoWalletSelection.Pick(new List<(Guid, decimal)> { (Cashback, 11.05m) }, Ambassador.ToString());
        r.Outcome.Should().Be(IikoWalletSelection.Outcome.PreferredMissing);
        r.WalletId.Should().Be(Ambassador);
    }

    [Fact]
    public void NoWallets()
        => IikoWalletSelection.Pick(new List<(Guid, decimal)>(), null).Outcome.Should().Be(IikoWalletSelection.Outcome.NoWallets);

    [Theory]
    [InlineData(null, "anything", true)]                                         // cüzdan təyin edilməyib — bugünkü kimi
    [InlineData("7dd50000-64fa-c2b3-6e83-08df2c4fda0c", "7DD50000-64FA-C2B3-6E83-08DF2C4FDA0C", true)]
    [InlineData("7dd50000-64fa-c2b3-6e83-08df2c4fda0c", "d0b10000-8bc3-62f6-adf1-08df1ee98316", false)] // keşbek cüzdanı → ambassador kartına yazılmasın
    [InlineData("7dd50000-64fa-c2b3-6e83-08df2c4fda0c", null, false)]
    public void MirrorAppliesToCard(string? programWallet, string? txWallet, bool expected)
        => IikoWalletSelection.MirrorAppliesToCard(programWallet, txWallet).Should().Be(expected);

    private const string PaulCashback = "e57e0000-26fe-9611-5eeb-08df4fc8e996";
    private const string PaulStamp = "e57e0000-26fe-9611-c1be-08df4fc8ffd0";

    /// <summary>PAUL: «Cashback» cüzdanı pul balansına, «Coffee Stamp» cüzdanı möhürlərə; üçüncü cüzdan heç nəyə.</summary>
    [Theory]
    [InlineData(PaulCashback, PaulStamp, PaulCashback, IikoWalletSelection.MirrorRole.Balance)]
    [InlineData(PaulCashback, PaulStamp, "E57E0000-26FE-9611-C1BE-08DF4FC8FFD0", IikoWalletSelection.MirrorRole.Stamps)]
    [InlineData(PaulCashback, PaulStamp, "03bf0000-6bec-ac1f-06e7-08de7b37c10a", IikoWalletSelection.MirrorRole.None)]   // Menecer Meal
    [InlineData(PaulCashback, null, PaulStamp, IikoWalletSelection.MirrorRole.None)]                                     // möhür cüzdanı seçilməyib
    [InlineData(null, PaulStamp, PaulStamp, IikoWalletSelection.MirrorRole.Stamps)]                                       // pul cüzdanı seçilməyib, möhür seçilib
    [InlineData(null, PaulStamp, PaulCashback, IikoWalletSelection.MirrorRole.Balance)]                                   // bugünkü: hamısı balansa
    [InlineData(null, null, PaulCashback, IikoWalletSelection.MirrorRole.Balance)]
    [InlineData(PaulCashback, PaulStamp, null, IikoWalletSelection.MirrorRole.None)]
    public void RoleFor(string? programWallet, string? stampWallet, string? txWallet, IikoWalletSelection.MirrorRole expected)
        => IikoWalletSelection.RoleFor(programWallet, stampWallet, txWallet).Should().Be(expected);
}
