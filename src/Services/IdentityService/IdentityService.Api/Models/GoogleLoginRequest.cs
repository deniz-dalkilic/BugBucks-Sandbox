using System.ComponentModel.DataAnnotations;

namespace IdentityService.Api.Models;

public class GoogleLoginRequest
{
    [Required]
    public string IdToken { get; set; } = string.Empty;
}
