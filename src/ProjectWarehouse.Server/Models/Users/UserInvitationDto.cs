namespace ProjectWarehouse.Server.Models.Users;

public class UserInvitationDto
{
    public Guid UserId { get; init; }
    public string Token { get; init; } = null!;
}
