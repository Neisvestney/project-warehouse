using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Models.Users;

public class InviteUserRequest
{
    [JsonRequired] [Required] [StringLength(256)] public string Username { get; init; } = null!;
    [StringLength(256)] public string? Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}
