using FluentAssertions;
using Loyalty.Business.Helpers;
using Loyalty.DataAccess.Entities.Users;

namespace Loyalty.Tests.Helpers;

/// <summary>
/// Refresh token qərarı: rotasiyanın cavabı client-ə çatmayanda (deploy zamanı restart, timeout, paralel
/// refresh) istifadəçi hesabdan çıxarılmamalıdır.
/// </summary>
public class RefreshTokenRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);

    private static RefreshToken Token(string value, DateTime? revokedAt = null, string? reason = null, int expiresInDays = 20)
        => new()
        {
            Token = value,
            ExpiresAt = Now.AddDays(expiresInDays),
            RevokedAt = revokedAt,
            ReasonRevoked = reason
        };

    private static RefreshToken Replaced(string value, int minutesAgo = 5)
        => Token(value, Now.AddMinutes(-minutesAgo), RefreshTokenRules.ReplacedReason);

    [Fact]
    public void ActiveToken_Rotates()
    {
        RefreshTokenRules.Decide(Token("a"), null, Now).Should().Be(RefreshDecision.Rotate);
    }

    [Fact]
    public void UnknownToken_IsRejected()
    {
        RefreshTokenRules.Decide(null, null, Now).Should().Be(RefreshDecision.Reject);
    }

    [Fact]
    public void ReplacedToken_WhoseSuccessorWasNeverUsed_GetsTheSuccessorAgain()
    {
        // Server tokeni dəyişib, amma cavab client-ə çatmayıb — client köhnə tokenlə qayıdır.
        RefreshTokenRules.Decide(Replaced("a"), Token("b"), Now).Should().Be(RefreshDecision.ReuseSuccessor);
    }

    [Fact]
    public void ReplacedToken_StillWorksDaysLater_AsLongAsSuccessorIsUnused()
    {
        // Client app-ı bir həftə sonra açır — yenə də köhnə tokenlə gəlir.
        RefreshTokenRules.Decide(Replaced("a", minutesAgo: 7 * 24 * 60), Token("b"), Now)
            .Should().Be(RefreshDecision.ReuseSuccessor);
    }

    [Fact]
    public void ReplacedToken_WhoseSuccessorWasUsed_IsRejected()
    {
        // Varis artıq rotasiya olunub → qanuni client yeni tokeni alıb; köhnəni göndərən o deyil.
        RefreshTokenRules.Decide(Replaced("a"), Replaced("b", minutesAgo: 1), Now).Should().Be(RefreshDecision.Reject);
    }

    [Fact]
    public void ReplacedToken_WithoutSuccessor_IsRejected()
    {
        RefreshTokenRules.Decide(Replaced("a"), null, Now).Should().Be(RefreshDecision.Reject);
    }

    [Fact]
    public void TokenRevokedForAnotherReason_IsRejected_EvenIfAnActiveTokenExists()
    {
        var revoked = Token("a", Now.AddMinutes(-5), "Password reset");

        RefreshTokenRules.NeedsSuccessor(revoked).Should().BeFalse();
        RefreshTokenRules.Decide(revoked, Token("b"), Now).Should().Be(RefreshDecision.Reject);
    }

    [Fact]
    public void ExpiredToken_IsRejected_WhetherActiveOrReplaced()
    {
        RefreshTokenRules.Decide(Token("a", expiresInDays: -1), null, Now).Should().Be(RefreshDecision.Reject);

        var replacedAndExpired = Replaced("a");
        replacedAndExpired.ExpiresAt = Now.AddSeconds(-1);
        RefreshTokenRules.Decide(replacedAndExpired, Token("b"), Now).Should().Be(RefreshDecision.Reject);
    }

    [Fact]
    public void ExpiredSuccessor_IsNotReissued()
    {
        RefreshTokenRules.Decide(Replaced("a"), Token("b", expiresInDays: -1), Now).Should().Be(RefreshDecision.Reject);
    }
}
