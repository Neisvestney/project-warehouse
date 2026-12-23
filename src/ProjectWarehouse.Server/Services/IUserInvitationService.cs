using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Users;

namespace ProjectWarehouse.Server.Services;

public interface IUserInvitationService
{
    Task<(UserInvitationDto? Invitation, AppProblemDetails? Error)> InviteAsync(
        InviteUserRequest request, CancellationToken ct = default);

    Task<(UserInvitationDto? Invitation, AppProblemDetails? Error)> ReissueAsync(Guid userId);

    Task<(InvitationInfoDto? Info, AppProblemDetails? Error)> GetAsync(Guid userId, string token);

    Task<AppProblemDetails?> AcceptAsync(Guid userId, string token, string password, CancellationToken ct = default);
}
