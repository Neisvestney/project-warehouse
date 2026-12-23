using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Users;

namespace ProjectWarehouse.Server.Services;

public interface IUserPasswordResetService
{
    Task<(UserInvitationDto? Link, AppProblemDetails? Error)> CreateLinkAsync(Guid userId, CancellationToken ct = default);
    Task<(InvitationInfoDto? Info, AppProblemDetails? Error)> GetAsync(Guid userId, string token);
    Task<AppProblemDetails?> AcceptAsync(Guid userId, string token, string password, CancellationToken ct = default);
}
