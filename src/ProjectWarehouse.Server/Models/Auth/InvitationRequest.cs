using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Models.Auth;

public class InvitationRequest
{
    [JsonRequired] public Guid UserId { get; init; }
    [JsonRequired] [Required] [StringLength(2048)] public string Token { get; init; } = null!;
}
