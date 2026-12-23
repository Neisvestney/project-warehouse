using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Users;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Tests;

public class UserInvitationTests(InvitationDatabase database) : IClassFixture<InvitationDatabase>
{
    [PostgresFact]
    public async Task ReissueRevokesOldLinkAndOnlySuccessfulPasswordConsumesNewLink()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var invitations = scope.ServiceProvider.GetRequiredService<IUserInvitationService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var request = new InviteUserRequest { Username = "invited" };
        var (first, error) = await invitations.InviteAsync(request);
        Assert.Null(error);
        Assert.NotNull(first);
        Assert.NotNull((await invitations.InviteAsync(request)).Error);
        var user = await users.FindByIdAsync(first.UserId.ToString());
        Assert.NotNull(user);
        Assert.False(await users.HasPasswordAsync(user));
        Assert.Equal(request.Username, (await invitations.GetAsync(first.UserId, first.Token)).Info?.Username);

        var (next, _) = await invitations.ReissueAsync(first.UserId);
        Assert.NotNull(next);
        Assert.Null((await invitations.GetAsync(first.UserId, first.Token)).Info);
        Assert.NotNull(await invitations.AcceptAsync(first.UserId, first.Token, "GoodPass1!"));
        Assert.NotNull(await invitations.AcceptAsync(next.UserId, next.Token, "x"));
        Assert.Null(await invitations.AcceptAsync(next.UserId, next.Token, "GoodPass1!"));
        Assert.NotNull(await invitations.AcceptAsync(next.UserId, next.Token, "OtherPass2!"));
        Assert.Null((await invitations.ReissueAsync(next.UserId)).Invitation);
        Assert.True(await users.CheckPasswordAsync(user, "GoodPass1!"));
    }

    [PostgresFact]
    public async Task AdminPasswordResetInvalidatesPendingInvitation()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var invitations = scope.ServiceProvider.GetRequiredService<IUserInvitationService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var (link, _) = await invitations.InviteAsync(new InviteUserRequest { Username = "reset" });
        Assert.NotNull(link);
        var user = await users.FindByIdAsync(link.UserId.ToString());
        Assert.NotNull(user);
        var reset = await users.GeneratePasswordResetTokenAsync(user);
        Assert.Null((await invitations.GetAsync(link.UserId, reset)).Info);
        Assert.True((await users.ResetPasswordAsync(user, reset, "AdminPass1!")).Succeeded);
        Assert.Null((await invitations.GetAsync(link.UserId, link.Token)).Info);
        Assert.NotNull(await invitations.AcceptAsync(link.UserId, link.Token, "OtherPass2!"));
        Assert.True(await users.CheckPasswordAsync(user, "AdminPass1!"));
    }

    [PostgresFact]
    public async Task ResetLinkPreservesAccessUntilUsedThenRevokesAllSessions()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var resets = scope.ServiceProvider.GetRequiredService<IUserPasswordResetService>();
        var invitations = scope.ServiceProvider.GetRequiredService<IUserInvitationService>();
        var sessions = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var versions = scope.ServiceProvider.GetRequiredService<SecurityVersionStore>();
        var user = new ApplicationUser { UserName = "reset-link" };
        Assert.True((await users.CreateAsync(user, "Original1!")).Succeeded);
        var version = await versions.GetVersionAsync(user.Id);
        var first = await sessions.IssueTokensAsync(user);
        var second = await sessions.IssueTokensAsync(user);
        var (old, _) = await resets.CreateLinkAsync(user.Id);
        Assert.NotNull(old);
        var (link, _) = await resets.CreateLinkAsync(user.Id);
        Assert.NotNull(link);
        Assert.NotNull(await resets.AcceptAsync(user.Id, old.Token, "Rejected1!"));
        Assert.Null((await invitations.GetAsync(user.Id, link.Token)).Info);
        Assert.Equal(user.UserName, (await resets.GetAsync(user.Id, link.Token)).Info?.Username);
        Assert.NotNull(await resets.AcceptAsync(user.Id, link.Token, "weak"));
        Assert.True(await users.CheckPasswordAsync(user, "Original1!"));
        Assert.Equal(version, await versions.GetVersionAsync(user.Id));
        var rotated = await RefreshAsync(first.RefreshToken);
        var verifiedBeforeReset = new ApplicationUser { Id = user.Id, PasswordHash = user.PasswordHash };

        Assert.Null(await resets.AcceptAsync(user.Id, link.Token, "Replacement1!"));
        await Assert.ThrowsAsync<StaleCredentialsException>(() => sessions.IssueTokensAsync(verifiedBeforeReset));
        Assert.Equal(version + 1, await versions.GetVersionAsync(user.Id));
        Assert.NotNull(await resets.AcceptAsync(user.Id, link.Token, "Replay1!"));
        await using var verification = database.Services.CreateAsyncScope();
        var manager = verification.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var updated = await manager.FindByIdAsync(user.Id.ToString());
        Assert.NotNull(updated);
        Assert.False(await manager.CheckPasswordAsync(updated, "Original1!"));
        Assert.True(await manager.CheckPasswordAsync(updated, "Replacement1!"));
        foreach (var token in new[] { first.RefreshToken, rotated.RefreshToken, second.RefreshToken })
            await Assert.ThrowsAsync<InvalidOperationException>(() => RefreshAsync(token));

        async Task<TokenResponse> RefreshAsync(string token)
        {
            await using var request = database.Services.CreateAsyncScope();
            return await request.ServiceProvider.GetRequiredService<ITokenService>().RefreshAsync(token);
        }
    }

    [PostgresFact]
    public async Task ConcurrentPasswordResetsHaveOneWinner()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var resets = scope.ServiceProvider.GetRequiredService<IUserPasswordResetService>();
        var user = new ApplicationUser { UserName = "concurrent-reset" };
        Assert.True((await users.CreateAsync(user, "Original1!")).Succeeded);
        var (link, _) = await resets.CreateLinkAsync(user.Id);
        Assert.NotNull(link);

        async Task<bool> Accept(string password)
        {
            await using var attempt = database.Services.CreateAsyncScope();
            var service = attempt.ServiceProvider.GetRequiredService<IUserPasswordResetService>();
            return await service.AcceptAsync(user.Id, link.Token, password) is null;
        }

        var results = await Task.WhenAll(Accept("FirstPass1!"), Accept("SecondPass2!"));
        Assert.Single(results, success => success);
    }

    [PostgresFact]
    public async Task PasswordResetCannotActivatePendingAccount()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var invitations = scope.ServiceProvider.GetRequiredService<IUserInvitationService>();
        var resets = scope.ServiceProvider.GetRequiredService<IUserPasswordResetService>();
        var (link, _) = await invitations.InviteAsync(new InviteUserRequest { Username = "pending-reset" });
        Assert.NotNull(link);
        Assert.Null((await resets.CreateLinkAsync(link.UserId)).Link);
        Assert.Null((await resets.GetAsync(link.UserId, link.Token)).Info);
        Assert.NotNull(await resets.AcceptAsync(link.UserId, link.Token, "WrongFlow1!"));
        Assert.Null(await invitations.AcceptAsync(link.UserId, link.Token, "Initial1!"));
        Assert.NotNull(await resets.AcceptAsync(link.UserId, link.Token, "WrongFlow1!"));
    }

    [PostgresFact]
    public async Task ConcurrentAcceptanceHasOneWinner()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var invitations = scope.ServiceProvider.GetRequiredService<IUserInvitationService>();
        var (link, _) = await invitations.InviteAsync(new InviteUserRequest { Username = "concurrent" });
        Assert.NotNull(link);

        async Task<bool> Accept(string password)
        {
            await using var attempt = database.Services.CreateAsyncScope();
            var service = attempt.ServiceProvider.GetRequiredService<IUserInvitationService>();
            return await service.AcceptAsync(link.UserId, link.Token, password) is null;
        }

        var results = await Task.WhenAll(Accept("FirstPass1!"), Accept("SecondPass2!"));
        Assert.Single(results, success => success);
    }
}

public sealed class InvitationDatabase : TokenDatabase
{
    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();
        services.AddAutoMapper(typeof(ApplicationUser).Assembly);
        services.AddHttpContextAccessor();
        services.AddSingleton<IRealtimeNotifier, SilentRealtime>();
        services.AddScoped<IChangeLogService, AppChangeLogService>();
        services.AddScoped<IChangeLogService<UserDetailDto>, UserDetailDtoChangelogService>();
        services.AddScoped<IUserInvitationService, UserInvitationService>();
        services.AddScoped<IUserPasswordResetService, UserPasswordResetService>();
    }

    private sealed class SilentRealtime : IRealtimeNotifier
    {
        public ValueTask PublishAsync(RealtimeAddress address, RealtimeEvent evt, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }
}
