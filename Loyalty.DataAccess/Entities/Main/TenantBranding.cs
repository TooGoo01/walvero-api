
using Loyalty.DataAccess.Abstractions;
using Loyalty.DataAccess.Entities.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Loyalty.DataAccess.Entities.Main
{
    public class TenantBranding:EntityBase,IEntity
    {
        public int TenantId { get; set; }

        // Logo and Images
        public string? LogoUrl { get; set; }
        public string? BackgroundImageUrl { get; set; }
        public string? IconUrl { get; set; }

        // Colors (Hex format)
        public string PrimaryColor { get; set; } = "#000000";
        public string SecondaryColor { get; set; } = "#FFFFFF";
        public string BackgroundColor { get; set; } = "#FFFFFF";
        public string TextColor { get; set; } = "#000000";

        // Branding Text
        public string? Description { get; set; }
        public string? Website { get; set; }

        // Display Settings
        public string? DefaultMenuView { get; set; }   // "grid" | "list", null = grid (tenant default, branch override edə bilər)
        public string? CategoryDescriptionColor { get; set; }    // hex #RRGGBB, null = default; kateqoriya override edə bilər
        public int? CategoryDescriptionFontSize { get; set; }    // px 10-40, null = default

        // Menyu elanı — tenant default; filialın öz elanı varsa o üstündür
        public string? AnnouncementAz { get; set; }
        public string? AnnouncementEn { get; set; }
        public string? AnnouncementRu { get; set; }
        public int? AnnouncementFontSize { get; set; }           // px 10-40, null = default

        // Bayram effektləri — public menyuda (tenant səviyyəsi, bütün filiallar)
        public bool FestiveSnow { get; set; }
        public bool FestiveBaubles { get; set; }
        public bool FestivePlaque { get; set; }
        public bool FestiveMusic { get; set; }
        public string? FestiveMusicUrl { get; set; }             // yüklənmiş audio; null → menu-app default treki

        // Navigation Property
        public Tenant Tenant { get; set; } = null!;
    }
}
