using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Users;

namespace ProjectWarehouse.Server.Services;

public class UserInvitationService(
    UserManager<ApplicationUser> userManager,
    ApplicationDbContext db,
    IMapper mapper,
    IChangeLogService<UserDetailDto> changeLogService) : IUserInvitationService
{
    private const string Purpose = "UserInvitation";

    public async Task<(UserInvitationDto? Invitation, AppProblemDetails? Error)> InviteAsync(
        InviteUserRequest request, CancellationToken ct = default)
    {
        var user = new ApplicationUser
        {
            UserName = request.Username,
            Email = request.Email,
            FirstName = request.FirstName,
            LastName = request.LastName,
        };

        try
        {
            return await db.Database.ExecuteInTransactionAsync<(UserInvitationDto?, AppProblemDetails?)>(
                "users.invite", async () =>
                {
                    var result = await userManager.CreateAsync(user);
                    if (!result.Succeeded)
                        return (null, HasError(result, nameof(IdentityErrorDescriber.DuplicateUserName))
                            ? UsernameTaken()
                            : IdentityValidation(result));

                    var invitation = await GenerateAsync(user);
                    await changeLogService.CompareAndSaveToChangelog(null, mapper.Map<UserDetailDto>(user));
                    return (invitation, null);
                }, ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsUsername(e))
        {
            return (null, UsernameTaken());
        }
    }

    public async Task<(UserInvitationDto? Invitation, AppProblemDetails? Error)> ReissueAsync(Guid userId)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return (null, AppProblems.NotFound(ErrorCode.UserNotFound, "User not found."));

        if (!await CanAcceptAsync(user))
            return (null, InvalidInvitation());

        var result = await userManager.UpdateSecurityStampAsync(user);
        if (!result.Succeeded)
            return (null, HasError(result, nameof(IdentityErrorDescriber.ConcurrencyFailure))
                ? InvalidInvitation()
                : IdentityValidation(result));

        return (await GenerateAsync(user), null);
    }

    public async Task<(InvitationInfoDto? Info, AppProblemDetails? Error)> GetAsync(Guid userId, string token)
    {
        var user = await VerifyAsync(userId, token);
        return user is null
            ? (null, InvalidInvitation())
            : (new InvitationInfoDto { Username = user.UserName! }, null);
    }

    public async Task<AppProblemDetails?> AcceptAsync(Guid userId, string token, string password,
        CancellationToken ct = default)
    {
        var user = await VerifyAsync(userId, token);
        if (user is null)
            return InvalidInvitation();

        return await db.Database.ExecuteInTransactionAsync<AppProblemDetails?>("auth.invitation.accept", async () =>
        {
            var before = await GetDetailsAsync(userId, ct);
            if (before is null)
                return InvalidInvitation();

            // Identity checks the concurrency stamp when storing the password and rotating the security stamp.
            var result = await userManager.AddPasswordAsync(user, password);
            if (!result.Succeeded)
                return HasError(result, nameof(IdentityErrorDescriber.ConcurrencyFailure)) ||
                    HasError(result, nameof(IdentityErrorDescriber.UserAlreadyHasPassword))
                    ? InvalidInvitation()
                    : PasswordValidationErrorsMapper.MapPasswordValidationErrors(result.Errors);

            var after = await GetDetailsAsync(userId, ct);
            await changeLogService.CompareAndSaveToChangelog(before, after);
            return null;
        }, ct);
    }

    private async Task<ApplicationUser?> VerifyAsync(Guid userId, string token)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || !await CanAcceptAsync(user))
            return null;

        return await userManager.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, Purpose, token)
            ? user
            : null;
    }

    private async Task<bool> CanAcceptAsync(ApplicationUser user) =>
        !await userManager.HasPasswordAsync(user) && !await userManager.IsLockedOutAsync(user);

    private async Task<UserInvitationDto> GenerateAsync(ApplicationUser user) => new()
    {
        UserId = user.Id,
        Token = await userManager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, Purpose),
    };

    private Task<UserDetailDto?> GetDetailsAsync(Guid userId, CancellationToken ct) => db.Users
        .Where(user => user.Id == userId)
        .ProjectTo<UserDetailDto>(mapper.ConfigurationProvider)
        .AsSplitQuery()
        .FirstOrDefaultAsync(ct);

    private static bool HasError(IdentityResult result, string code) => result.Errors.Any(error => error.Code == code);

    private static AppProblemDetails InvalidInvitation() =>
        AppProblems.UnprocessableEntity("root", ErrorCode.TokenInvalid, "Invitation is no longer valid.");

    private static AppProblemDetails UsernameTaken() =>
        AppProblems.ConflictField("username", ErrorCode.UserAlreadyExists, "Username is already taken.");

    private static AppProblemDetails IdentityValidation(IdentityResult result) =>
        AppProblems.UnprocessableEntities(result.Errors.Select(error =>
            ("root", ErrorCode.ValidationError, error.Description, (IReadOnlyDictionary<string, object>?)null)));
}
