using FluentAssertions;
using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Helpers;

namespace Loyalty.Tests.Helpers;

/// <summary>Davam sualları sətrinin (marker) cavabdan ayrılması — tam cavabda və streaming-də.</summary>
public class AssistantSuggestionsTests
{
    [Fact]
    public void Split_SeparatesTextAndSuggestions()
    {
        var (text, suggestions) = AssistantSuggestions.Split(
            "Port Marine-də Americano 6 ₼-dır.\n<<SUGGEST>> Port Marine menyusu | Ən yaxın filial | Kampaniyalar");

        text.Should().Be("Port Marine-də Americano 6 ₼-dır.");
        suggestions.Should().Equal("Port Marine menyusu", "Ən yaxın filial", "Kampaniyalar");
    }

    [Fact]
    public void Split_WithoutMarker_ReturnsWholeText()
    {
        var (text, suggestions) = AssistantSuggestions.Split("Yalnız Walvero məkanları ilə kömək edə bilərəm.");

        text.Should().Be("Yalnız Walvero məkanları ilə kömək edə bilərəm.");
        suggestions.Should().BeEmpty();
    }

    [Fact]
    public void Split_LimitsToThree_DropsDuplicatesAndOverlong()
    {
        var tooLong = new string('a', 100);
        var (_, suggestions) = AssistantSuggestions.Split($"Cavab\n<<SUGGEST>> Bir | bir | {tooLong} | İki | Üç | Dörd\nartıq mətn");

        suggestions.Should().Equal("Bir", "İki", "Üç");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(1000)]
    public void StreamFilter_NeverLeaksMarker_WhateverTheChunking(int chunkSize)
    {
        const string full = "Burger Baku <yaxındır> 1 < 2.\n<<SUGGEST>> Menyu | Qiymətlər";
        var filter = new SuggestionStreamFilter();
        var shown = new System.Text.StringBuilder();

        for (var i = 0; i < full.Length; i += chunkSize)
            shown.Append(filter.Append(full.Substring(i, Math.Min(chunkSize, full.Length - i))));
        shown.Append(filter.Flush());

        shown.ToString().Should().Be("Burger Baku <yaxındır> 1 < 2.\n");
    }

    [Fact]
    public void StreamFilter_WithoutMarker_FlushReturnsHeldTail()
    {
        var filter = new SuggestionStreamFilter();
        var shown = filter.Append("a << b") + filter.Append(" <<S") + filter.Flush();

        shown.Should().Be("a << b <<S");
    }
}

/// <summary>Chatbot sorğusunun server tərəfdə məhdudlaşdırılması.</summary>
public class ChatbotRequestGuardTests
{
    private static ChatMessageDto U(string c) => new() { Role = "user", Content = c };
    private static ChatMessageDto A(string c) => new() { Role = "assistant", Content = c };

    [Fact]
    public void Sanitize_RejectsEmptyAndAssistantLast()
    {
        ChatbotRequestGuard.Sanitize(null).Should().NotBeNull();
        ChatbotRequestGuard.Sanitize(new ChatbotAskRequest()).Should().NotBeNull();
        ChatbotRequestGuard.Sanitize(new ChatbotAskRequest { Messages = { U("  ") } }).Should().NotBeNull();
        ChatbotRequestGuard.Sanitize(new ChatbotAskRequest { Messages = { U("salam"), A("salam") } }).Should().NotBeNull();
    }

    [Fact]
    public void Sanitize_RejectsOverlongQuestion()
    {
        var req = new ChatbotAskRequest { Messages = { U(new string('x', ChatbotRequestGuard.MaxUserChars + 1)) } };
        ChatbotRequestGuard.Sanitize(req).Should().Be("Sual çox uzundur.");
    }

    [Fact]
    public void Sanitize_KeepsLastWindow_AndTruncatesOlderMessages()
    {
        var req = new ChatbotAskRequest();
        for (var i = 0; i < 40; i++)
        {
            req.Messages.Add(U(new string('u', 5000)));
            req.Messages.Add(A(new string('a', 9000)));
        }
        req.Messages.Add(U("son sual"));

        ChatbotRequestGuard.Sanitize(req).Should().BeNull();

        req.Messages.Should().HaveCount(ChatbotRequestGuard.MaxMessages);
        req.Messages[^1].Content.Should().Be("son sual");
        req.Messages.Where(m => m.Role == "user").Should().OnlyContain(m => m.Content.Length <= ChatbotRequestGuard.MaxUserChars);
        req.Messages.Where(m => m.Role == "assistant").Should().OnlyContain(m => m.Content.Length <= ChatbotRequestGuard.MaxAssistantChars);
    }

    [Theory]
    [InlineData("9.9.9.9, 85.132.1.7:51234", "10.0.0.1", "85.132.1.7")]
    [InlineData("85.132.1.7", "10.0.0.1", "85.132.1.7")]
    [InlineData("[2a02:ed0::1]:443", "10.0.0.1", "2a02:ed0::1")]
    [InlineData("2a02:ed0::1", "10.0.0.1", "2a02:ed0::1")]
    [InlineData("", "10.0.0.1", "10.0.0.1")]
    [InlineData(null, null, null)]
    public void ClientIp_UsesLastForwardedHop(string? forwarded, string? remote, string? expected)
    {
        ChatbotRequestGuard.ClientIp(forwarded, remote).Should().Be(expected);
    }
}
