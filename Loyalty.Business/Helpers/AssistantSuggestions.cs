using System.Text;

namespace Loyalty.Business.Helpers
{
    /// <summary>
    /// Model cavabın sonuna `&lt;&lt;SUGGEST&gt;&gt; sual 1 | sual 2` sətri əlavə edir (davam sualları).
    /// Bu sinif həmin sətri mətndən ayırır. Pure, test olunur.
    /// </summary>
    public static class AssistantSuggestions
    {
        public const string Marker = "<<SUGGEST>>";
        private const int MaxSuggestions = 3;
        private const int MaxSuggestionLength = 80;

        /// <summary>Cavabı görünən mətnə və davam suallarına ayırır. Marker yoxdursa siyahı boşdur.</summary>
        public static (string Text, List<string> Suggestions) Split(string? content)
        {
            if (string.IsNullOrEmpty(content)) return (string.Empty, new List<string>());

            var idx = content.IndexOf(Marker, StringComparison.Ordinal);
            if (idx < 0) return (content.Trim(), new List<string>());

            var text = content[..idx].Trim();
            var tail = content[(idx + Marker.Length)..];
            // Yalnız marker sətri — model ondan sonra nəsə yazsa da nəzərə alınmır.
            var lineEnd = tail.IndexOf('\n');
            if (lineEnd >= 0) tail = tail[..lineEnd];

            var suggestions = tail
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Trim(' ', '-', '•', '"', '\'', '`'))
                .Where(s => s.Length > 1 && s.Length <= MaxSuggestionLength)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxSuggestions)
                .ToList();

            return (text, suggestions);
        }
    }

    /// <summary>
    /// Streaming zamanı marker sətrinin istifadəçiyə axmasının qarşısını alır: gələn parçaları toplayır və
    /// yalnız "marker-in bir hissəsi ola bilməyən" mətni buraxır. Marker görünən kimi axın dayanır.
    /// </summary>
    public sealed class SuggestionStreamFilter
    {
        private readonly StringBuilder _full = new();
        private int _emitted;
        private bool _markerSeen;

        /// <summary>Yeni parçanı əlavə edir, indi göstərilə bilən mətni qaytarır (boş ola bilər).</summary>
        public string Append(string piece)
        {
            if (_markerSeen || string.IsNullOrEmpty(piece)) return string.Empty;
            _full.Append(piece);
            var full = _full.ToString();

            var idx = full.IndexOf(AssistantSuggestions.Marker, _emitted, StringComparison.Ordinal);
            if (idx >= 0)
            {
                _markerSeen = true;
                return Take(full, idx);
            }

            // Sonda marker-in başlanğıcı ola biləcək hissəni saxla ("<<SUG" kimi).
            var hold = 0;
            var max = Math.Min(AssistantSuggestions.Marker.Length - 1, full.Length - _emitted);
            for (var len = max; len > 0; len--)
            {
                if (string.CompareOrdinal(full, full.Length - len, AssistantSuggestions.Marker, 0, len) == 0)
                {
                    hold = len;
                    break;
                }
            }
            return Take(full, full.Length - hold);
        }

        /// <summary>Axın bitdi: saxlanmış, amma marker olmadığı məlum olan qalıq mətn.</summary>
        public string Flush()
        {
            if (_markerSeen) return string.Empty;
            return Take(_full.ToString(), _full.Length);
        }

        private string Take(string full, int end)
        {
            if (end <= _emitted) return string.Empty;
            var chunk = full[_emitted..end];
            _emitted = end;
            return chunk;
        }
    }
}
