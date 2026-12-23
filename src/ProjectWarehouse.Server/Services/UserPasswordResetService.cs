using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Users;

namespace ProjectWarehouse.Server.Services;

public class UserPasswordResetService(
    UserManager<ApplicationUser> userManager,
    ApplicationDbContext db,
    IEntityLockService locks,
    SecurityVersionStore versionStore) : IUserPasswordResetService
{
    public async Task<(UserInvitationDto? Link, AppProblemDetails? Error)> CreateLinkAsync(Guid userId,
        CancellationToken ct = default)
    {
        try
        {
            return await db.Database.ExecuteInTransactionAsync<(UserInvitationDto?, AppProblemDetails?)>(
                "users.password_reset_link", async () =>
                {
                    await locks.LockAsync<ApplicationUser>(userId, ct);
                    var user = await LoadForUpdateAsync(userId, ct);
                    if (user is null)
                        return (null, AppProblems.NotFound(ErrorCode.UserNotFound, "User not found."));
                    if (!await userManager.HasPasswordAsync(user))
                        return (null, AppProblems.UnprocessableEntity("root", ErrorCode.ValidationError,
                            "A password reset link requires an existing password."));

                    var result = await userManager.UpdateSecurityStampAsync(user);
                    if (!result.Succeeded)
                        return (null, AppProblems.UnprocessableEntities(result.Errors.Select(error =>
                            ("root", ErrorCode.ValidationError, error.Description, (IReadOnlyDictionary<string, object>?)null))));

                    return (new UserInvitationDto
                    {
                        UserId = user.Id,
                        Token = await userManager.GeneratePasswordResetTokenAsync(user),
                    }, null);
                }, ct);
        }
        catch (EntityLockedException)
        {
            return (null, UserLocked());
        }
    }

    public async Task<(InvitationInfoDto? Info, AppProblemDetails? Error)> GetAsync(Guid userId, string token)
    {
        var user = await FindVerifiedUserAsync(userId, token);
        return user is null ? (null, InvalidLink()) : (new InvitationInfoDto { Username = user.UserName! }, null);
    }

    public async Task<AppProblemDetails?> AcceptAsync(Guid userId, string token, string password,
        CancellationToken ct = default)
    {
        if (await FindVerifiedUserAsync(userId, token, ct) is null)
            return InvalidLink();

        AppProblemDetails? error;
        try
        {
            error = await db.Database.ExecuteInTransactionAsync<AppProblemDetails?>(
                "auth.password_reset.accept", async () =>
                {
                    await locks.LockAsync<ApplicationUser>(userId, ct);
                    var user = await LoadForUpdateAsync(userId, ct);
                    if (user is null || !await userManager.HasPasswordAsync(user))
                        return InvalidLink();

                    var result = await userManager.ResetPasswordAsync(user, token, password);
                    if (!result.Succeeded)
                        return result.Errors.Any(error => error.Code is nameof(IdentityErrorDescriber.InvalidToken)
                                or nameof(IdentityErrorDescriber.ConcurrencyFailure))
                            ? InvalidLink()
                            : PasswordValidationErrorsMapper.MapPasswordValidationErrors(result.Errors);

                    user.SecurityVersion++;
                    await db.SaveChangesAsync(ct);
                    // Old tokens must not trigger reuse detection against sessions created after the reset.
                    await db.RefreshTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);
                    return null;
                });
        }
        catch (EntityLockedException)
        {
            return UserLocked();
        }

        if (error is null)
            versionStore.Evict(userId);
        return error;
    }

    private async Task<ApplicationUser?> FindVerifiedUserAsync(Guid userId, string token, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || !await userManager.HasPasswordAsync(user))
            return null;

        return await userManager.VerifyUserTokenAsync(user, userManager.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token) ? user : null;
    }

    private async Task<ApplicationUser?> LoadForUpdateAsync(Guid userId, CancellationToken ct)
    {
        if (db.Users.Local.FirstOrDefault(u => u.Id == userId) is not { } tracked)
            return await db.Users.FindAsync([userId], ct);

        var entry = db.Entry(tracked);
        await entry.ReloadAsync(ct);
        return entry.State == EntityState.Detached ? null : tracked;
    }

    private static AppProblemDetails InvalidLink() =>
        AppProblems.UnprocessableEntity("root", ErrorCode.TokenInvalid, "Password reset link is no longer valid.");

    private static AppProblemDetails UserLocked() =>
        AppProblems.Conflict(ErrorCode.EntityLocked, "The user is being changed by another request; nothing was written.");
}
