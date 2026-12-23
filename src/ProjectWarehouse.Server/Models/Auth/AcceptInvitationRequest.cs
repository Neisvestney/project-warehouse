using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Models.Auth;

public class AcceptInvitationRequest : InvitationRequest
{
    [JsonRequired] [Required] [StringLength(256)] public string Password { get; init; } = null!;
}
