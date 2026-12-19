using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Loyalty.Business.Dtos.Post.Main
{
        public class AddTenantBrandingDto
        {
            public int TenantId { get; set; }
            public IFormFile? LogoFile { get; set; }
            public string? LogoUrl { get; set; }
            public IFormFile? BackgroundImageFile { get; set; }
            public string? BackgroundImageUrl { get; set; }
            public string PrimaryColor { get; set; } = "#000000";
            public string SecondaryColor { get; set; } = "#FFFFFF";
            public string? BackgroundColor { get; set; }
            public string? TextColor { get; set; }
            public string? Description { get; set; }
            public string? Website { get; set; }
            public string? DefaultMenuView { get; set; }
            public string? CategoryDescriptionColor { get; set; }
            public int? CategoryDescriptionFontSize { get; set; }

            // Form binding "" → null edir; elan yalnız bu flag true olanda yazılır ki,
            // elan sahələrini göndərməyən klientlər mövcud elanı silməsin.
            public bool UpdateAnnouncement { get; set; }
            public string? AnnouncementAz { get; set; }
            public string? AnnouncementEn { get; set; }
            public string? AnnouncementRu { get; set; }
            public int? AnnouncementFontSize { get; set; }

            // Bayram effektləri yalnız bu flag true olanda yazılır ki,
            // bu sahələri göndərməyən klientlər (walvero-nextjs) onları sıfırlamasın.
            public bool UpdateFestive { get; set; }
            public bool FestiveSnow { get; set; }
            public bool FestiveBaubles { get; set; }
            public bool FestivePlaque { get; set; }
            public bool FestiveMusic { get; set; }
            public IFormFile? FestiveMusicFile { get; set; }
            public bool RemoveFestiveMusic { get; set; }
        }
}
