using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Loyalty.Business.Dtos.Post.Main
{
    /// <summary>Seçilmiş menyu itemlərini arxivə göndərir (Archived=true) və ya arxivdən qaytarır.</summary>
    public class SetMenuItemsArchivedDto
    {
        public int TenantId { get; set; }

        [Required]
        public List<int> Ids { get; set; } = new();

        public bool Archived { get; set; }
    }
}
