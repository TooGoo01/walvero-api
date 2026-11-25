using Loyalty.Business.Dtos.Chatbot;

namespace Loyalty.Business.Helpers
{
    /// <summary>
    /// Chatbot sorğusunun server tərəfdə məhdudlaşdırılması. Tarixçə client-dən gəlir (backend stateless),
    /// ona görə API-ni birbaşa çağıran istədiyi qədər mesaj göndərə bilərdi — burada kəsilir. Pure, test olunur.
    /// </summary>
    public static class ChatbotRequestGuard
    {
        /// <summary>Modelə gedən tarixçə pəncərəsi (app da 12 göndərir).</summary>
        public const int MaxMessages = 12;
        public const int MaxUserChars = 1000;
        public const int MaxAssistantChars = 4000;

        /// <summary>
        /// Sorğunu yerində təmizləyir: boş mesajları atır, son <see cref="MaxMessages"/> mesajı saxlayır,
        /// uzun mesajları kəsir. Sorğu qəbul edilə bilməzsə istifadəçiyə göstəriləcək xəta mətnini qaytarır.
        /// </summary>
        public static string? Sanitize(ChatbotAskRequest? request)
        {
            if (request?.Messages is null) return "Mesaj boşdur.";

            var messages = request.Messages
                .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Content))
                .ToList();
            if (messages.Count == 0) return "Mesaj boşdur.";

            var last = messages[^1];
            if (IsAssistant(last)) return "Mesaj boşdur.";
            if (last.Content.Length > MaxUserChars) return "Sual çox uzundur.";

            if (messages.Count > MaxMessages)
                messages = messages.GetRange(messages.Count - MaxMessages, MaxMessages);

            foreach (var m in messages)
            {
                var max = IsAssistant(m) ? MaxAssistantChars : MaxUserChars;
                if (m.Content.Length > max) m.Content = m.Content[..max];
            }

            request.Messages = messages;
            return null;
        }

        private static bool IsAssistant(ChatMessageDto m)
            => string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Rate-limit üçün müştəri IP-si. Azure App Service ön ucu real IP-ni `X-Forwarded-For`-un SONUNA
        /// əlavə edir (əvvəlki hissələri client özü yaza bilər, ona görə etibarsızdır). Header yoxdursa
        /// birbaşa bağlantının ünvanı.
        /// </summary>
        public static string? ClientIp(string? forwardedFor, string? remoteIp)
        {
            if (!string.IsNullOrWhiteSpace(forwardedFor))
            {
                var last = forwardedFor.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .LastOrDefault();
                var ip = StripPort(last);
                if (!string.IsNullOrEmpty(ip)) return ip;
            }
            return string.IsNullOrWhiteSpace(remoteIp) ? null : remoteIp;
        }

        private static string? StripPort(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (value.StartsWith('['))
            {
                var end = value.IndexOf(']');
                return end > 1 ? value[1..end] : value;
            }
            // IPv4:port — tək ':' var. IPv6-da (port-suz) bir neçə ':' olur, toxunmuruq.
            var firstColon = value.IndexOf(':');
            if (firstColon > 0 && firstColon == value.LastIndexOf(':')) return value[..firstColon];
            return value;
        }
    }
}
