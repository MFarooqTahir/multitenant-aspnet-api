using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Multitenant.Application.Abstractions.Identity;
using Multitenant.Application.Abstractions.Tenancy;
using Multitenant.Application.Configuration.Auth;
using Multitenant.Application.Configuration.Identity;
using Multitenant.Application.Configuration.Jwt;
using Multitenant.Application.Contracts.Auth;
using Multitenant.Application.Contracts.Results;
using Multitenant.Application.Contracts.Users;
using Multitenant.Application.Errors.Exceptions;
using Multitenant.Domain.Entities;
using Multitenant.Infrastructure.Persistence;

namespace Multitenant.Infrastructure.Identity;

/// <summary>
/// Implements the authentication lifecycle: password login, optional two-factor,
/// refresh-token rotation, logout, email confirmation and registration.
/// </summary>
/// <remarks>
/// Tenant-filtered tables are protected by global query filters, so a user lookup that
/// runs before a tenant is known uses <c>IgnoreQueryFilters()</c> together with an
/// explicit tenant predicate. The tenant context is then set before Identity writes.
/// <c>RefreshTokens</c> is deliberately unfiltered and uses unique hashes plus explicit
/// tenant predicates for pre-resolution revocation.
/// </remarks>
public sealed class AuthService(
    AppDbContext dbContext,
    TenantRowLock tenantRowLock,
    UserManager<AppUser> userManager,
    SignInManager<AppUser> signInManager,
    ITenantContext tenantContext,
    IUserProvisioningService userProvisioning,
    ICurrentUser currentUser,
    IJwtTokenGenerator jwtTokenGenerator,
    RefreshTokenManager refreshTokenManager,
    IAccountEmailService accountEmailService,
    IOptions<AuthOptions> authOptions,
    IOptions<IdentityFeatureOptions> identityOptions,
    IOptions<JwtOptions> jwtOptions,
    TimeProvider timeProvider) : IAuthService
{
    private readonly AuthOptions _auth = authOptions.Value;
    private readonly IdentityFeatureOptions _identity = identityOptions.Value;
    private readonly JwtOptions _jwt = jwtOptions.Value;

    // A real Identity hash, computed once, used on login misses so an unknown
    // tenant/user costs roughly the same password-hash time as an existing user.
    private static readonly Lazy<string> DummyPasswordHash = new(() =>
        new PasswordHasher<AppUser>().HashPassword(new AppUser(), "timing-oracle-dummy-password"));

    public async Task<LoginResult> LoginAsync(
        LoginRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        var tenant = await FindTenantBySlugAsync(request.TenantSlug, cancellationToken);
        if (tenant is null || !tenant.IsActive)
        {
            VerifyDummyPassword(request.Password);
            throw new UnauthorizedException();
        }

        // The tenant context must be resolved before password verification: a failed
        // attempt updates the user's lockout counters, and the auditing interceptor
        // requires a resolved tenant for that write. The slug is client-supplied, so
        // this does not leak tenant existence, and the context is scoped to the request.
        tenantContext.SetTenant(tenant.Id, tenant.Slug);

        var user = await FindUserByEmailAsync(tenant.Id, request.Email, cancellationToken);
        if (user is null || !user.IsActive)
        {
            VerifyDummyPassword(request.Password);
            throw new UnauthorizedException();
        }

        var password = await signInManager.CheckPasswordSignInAsync(
            user,
            request.Password,
            lockoutOnFailure: true);

        if (!password.Succeeded)
        {
            throw new UnauthorizedException();
        }

        // Checked only after the password succeeds, so an anonymous caller cannot
        // use the email_not_confirmed response to enumerate registered addresses.
        if (_identity.RequireConfirmedEmail && !user.EmailConfirmed)
        {
            throw new ForbiddenException(
                "Email confirmation is required before signing in.",
                "email_not_confirmed");
        }

        if (_identity.EnableTwoFactor && user.TwoFactorEnabled)
        {
            var challenge = jwtTokenGenerator.CreateTwoFactorChallenge(user);
            return new LoginTwoFactorRequired(
                challenge.Value,
                SecondsUntil(challenge.ExpiresAtUtc));
        }

        var role = await GetRoleAsync(user);
        return new LoginSuccess(
            await IssueTokensAsync(user, role, tenant.Slug, ipAddress, cancellationToken));
    }

    public async Task<UserResponse> RegisterAsync(
        RegisterRequest request,
        CancellationToken cancellationToken)
    {
        // The endpoint is restricted to the tenant's Owners and Admins (ManageTenant
        // policy) and only ever adds a Member to the caller's own tenant. Anonymous
        // self-service joining is deliberately not supported: knowing a slug must
        // not be enough to read a tenant's data.
        var tenantId = tenantContext.TenantId ?? throw new UnauthorizedException();
        var tenantSlug = tenantContext.Slug ?? throw new UnauthorizedException();

        // The slug is validated rather than trusted so an admin of one tenant
        // cannot create users inside another one.
        if (!string.Equals(
                TenantSlug.Normalize(request.TenantSlug),
                tenantSlug,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ForbiddenException(
                "You can only register users in your own tenant.",
                "tenant_mismatch");
        }

        // Re-check the caller's live role under the tenant lock. The access token
        // was valid when the request began, but an Owner may have demoted this
        // Admin while the request was in flight.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await tenantRowLock.AcquireAsync(cancellationToken);

        var actor = await dbContext.Users
            .FirstOrDefaultAsync(x => x.Id == currentUser.UserId, cancellationToken)
            ?? throw new UnauthorizedException();

        if (!actor.IsActive)
        {
            throw new UnauthorizedException();
        }

        var actorRole = TenantRoles.Normalize(await GetRoleAsync(actor));
        if (actorRole is not (TenantRoles.Owner or TenantRoles.Admin))
        {
            throw new ForbiddenException("Members cannot register users.", "role_not_allowed");
        }

        var user = await userProvisioning.CreateAsync(
            tenantId,
            tenantSlug,
            request.Email,
            request.DisplayName,
            request.Password,
            TenantRoles.Member,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        // Delivery is a side effect and must not hold the tenant lock or roll back
        // an already-committed user.
        await accountEmailService.SendConfirmationEmailAsync(user, cancellationToken);

        return userProvisioning.ToResponse(user, TenantRoles.Member);
    }

    public async Task<AuthTokens> RefreshAsync(
        string refreshToken,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        var stored = await dbContext.RefreshTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.TokenHash == RefreshTokenManager.Hash(refreshToken),
                cancellationToken) ?? throw InvalidRefreshToken();

        // Presenting an already-rotated token means the token was stolen or replayed.
        // Revoke the whole family so neither party can continue.
        if (stored.RevokedAtUtc is not null)
        {
            await refreshTokenManager.RevokeFamilyAsync(
                stored.TenantId,
                stored.FamilyId,
                "refresh_token_reuse",
                cancellationToken);

            throw InvalidRefreshToken();
        }

        var now = timeProvider.GetUtcNow();
        if (stored.ExpiresAtUtc <= now)
        {
            throw new UnauthorizedException("Refresh token has expired.", "refresh_token_expired");
        }

        var state = await (
                from tokenUser in dbContext.Users.IgnoreQueryFilters()
                join tenant in dbContext.Tenants on tokenUser.TenantId equals tenant.Id
                where tokenUser.Id == stored.UserId && tokenUser.TenantId == stored.TenantId
                select new
                {
                    User = tokenUser,
                    tenant.IsActive,
                    tenant.Slug,
                    Role = (
                        from userRole in dbContext.UserRoles
                        join role in dbContext.Roles on userRole.RoleId equals role.Id
                        where userRole.UserId == tokenUser.Id
                        select role.Name
                    ).FirstOrDefault(),
                })
            .FirstOrDefaultAsync(cancellationToken);

        if (state is null || !state.User.IsActive || !state.IsActive)
        {
            throw InvalidRefreshToken();
        }

        var user = state.User;

        // Sessions created while confirmation was optional must not keep minting
        // access tokens after RequireConfirmedEmail is switched on.
        if (_identity.RequireConfirmedEmail && !user.EmailConfirmed)
        {
            throw new ForbiddenException(
                "Email confirmation is required before signing in.",
                "email_not_confirmed");
        }

        tenantContext.SetTenant(user.TenantId, state.Slug);
        var role = state.Role ?? TenantRoles.Member;
        var replacementId = Guid.CreateVersion7();

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Conditional update: only the request that wins the race can rotate this token.
        var rotated = await dbContext.RefreshTokens
            .Where(x => x.Id == stored.Id && x.TenantId == stored.TenantId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.RevokedAtUtc, now)
                    .SetProperty(x => x.ReplacedByTokenId, replacementId)
                    .SetProperty(x => x.RevokedReason, "rotated"),
                cancellationToken);

        if (rotated == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            await refreshTokenManager.RevokeFamilyAsync(
                stored.TenantId,
                stored.FamilyId,
                "refresh_token_reuse",
                cancellationToken);

            throw InvalidRefreshToken();
        }

        if (_auth.SingleSessionPerUser)
        {
            EnsureSucceeded(
                await userManager.UpdateSecurityStampAsync(user),
                "update the security stamp");

            await refreshTokenManager.RevokeAllForUserAsync(
                user.TenantId,
                user.Id,
                "single_session",
                cancellationToken);
        }

        var accessToken = jwtTokenGenerator.CreateAccessToken(user, role, state.Slug);
        var (rawToken, _) = refreshTokenManager.Create(user, ipAddress, stored.FamilyId, replacementId);

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new AuthTokens(accessToken.Value, rawToken, SecondsUntil(accessToken.ExpiresAtUtc));
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var stored = await dbContext.RefreshTokens
            .FirstOrDefaultAsync(
                x => x.TokenHash == RefreshTokenManager.Hash(refreshToken),
                cancellationToken);

        if (stored is null || stored.RevokedAtUtc is not null)
        {
            return;
        }

        // The endpoint is authenticated, but the refresh token identifies the
        // session. Never let one caller revoke another user's session, even if
        // they somehow obtained its token.
        if (stored.UserId != currentUser.UserId)
        {
            return;
        }

        stored.RevokedAtUtc = timeProvider.GetUtcNow();
        stored.RevokedReason = "logout";
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task LogoutAllAsync(CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(cancellationToken);

        // The stamp invalidates access tokens and the update revokes refresh tokens.
        // They must commit together: a partial logout-everywhere is not a safe state.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        EnsureSucceeded(
            await userManager.UpdateSecurityStampAsync(user),
            "update the security stamp");

        await refreshTokenManager.RevokeAllForUserAsync(
            user.TenantId,
            user.Id,
            "logout_all",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ConfirmEmailAsync(Guid userId, string token, CancellationToken cancellationToken)
    {
        // Confirmation is always allowed. The feature flag gates login, not the
        // ability to confirm: emails are sent during onboarding/registration even
        // when confirmation is optional, so the link must keep working.
        var user = await dbContext.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
            ?? throw InvalidConfirmationToken();

        var tenant = await FindTenantByIdAsync(user.TenantId, cancellationToken)
            ?? throw InvalidConfirmationToken();

        if (!tenant.IsActive)
        {
            throw InvalidConfirmationToken();
        }

        tenantContext.SetTenant(tenant.Id, tenant.Slug);

        var result = await userManager.ConfirmEmailAsync(user, token);
        if (!result.Succeeded)
        {
            throw InvalidConfirmationToken();
        }
    }

    public async Task ResendConfirmationAsync(
        string tenantSlug,
        string email,
        CancellationToken cancellationToken)
    {
        // Nothing to resend when confirmation is optional: the endpoint still
        // returns 202 so callers cannot probe which addresses exist.
        if (!_identity.RequireConfirmedEmail)
        {
            return;
        }

        var tenant = await FindTenantBySlugAsync(tenantSlug, cancellationToken);
        if (tenant is null || !tenant.IsActive)
        {
            return;
        }

        tenantContext.SetTenant(tenant.Id, tenant.Slug);

        var user = await FindUserByEmailAsync(tenant.Id, email, cancellationToken);
        if (user is null || user.EmailConfirmed || !user.IsActive)
        {
            return;
        }

        await accountEmailService.SendConfirmationEmailAsync(user, cancellationToken);
    }

    public async Task<TwoFactorSetupResponse> SetupTwoFactorAsync(CancellationToken cancellationToken)
    {
        EnsureFeature(_identity.EnableTwoFactor);
        var user = await GetCurrentUserAsync(cancellationToken);

        if (user.TwoFactorEnabled)
        {
            throw new ConflictException(
                "Two-factor authentication is already enabled.",
                "two_factor_already_enabled");
        }

        // Never disclose an existing enrollment secret. Starting enrollment always
        // rotates the key (and security stamp), so the secret is shown only once.
        EnsureSucceeded(
            await userManager.ResetAuthenticatorKeyAsync(user),
            "reset the authenticator key");

        var key = await userManager.GetAuthenticatorKeyAsync(user);

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("Could not create an authenticator key.");
        }

        var issuer = Uri.EscapeDataString(_jwt.Issuer);
        var account = Uri.EscapeDataString(user.Email ?? user.Id.ToString());
        var authenticatorUri = $"otpauth://totp/{issuer}:{account}?secret={key}&issuer={issuer}&digits=6";

        return new TwoFactorSetupResponse(key, authenticatorUri);
    }

    public async Task<TwoFactorEnabledResponse> EnableTwoFactorAsync(
        string code,
        CancellationToken cancellationToken)
    {
        EnsureFeature(_identity.EnableTwoFactor);
        var user = await GetCurrentUserAsync(cancellationToken);
        await VerifyAuthenticatorCodeAsync(user, code);

        user.TwoFactorEnabled = true;
        EnsureSucceeded(
            await userManager.SetTwoFactorEnabledAsync(user, true),
            "enable two-factor authentication");

        var recoveryCodes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10) ?? [];
        return new TwoFactorEnabledResponse([.. recoveryCodes]);
    }

    public async Task DisableTwoFactorAsync(string code, CancellationToken cancellationToken)
    {
        EnsureFeature(_identity.EnableTwoFactor);
        var user = await GetCurrentUserAsync(cancellationToken);
        await VerifyAuthenticatorCodeAsync(user, code);

        EnsureSucceeded(
            await userManager.SetTwoFactorEnabledAsync(user, false),
            "disable two-factor authentication");

        EnsureSucceeded(
            await userManager.ResetAuthenticatorKeyAsync(user),
            "reset the authenticator key");
    }

    public async Task<AuthTokens> VerifyTwoFactorAsync(
        TwoFactorVerifyRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        EnsureFeature(_identity.EnableTwoFactor);

        if (!jwtTokenGenerator.TryValidateTwoFactorChallenge(
                request.TwoFactorToken,
                out var userId,
                out var tenantId,
                out var challengeStamp))
        {
            throw InvalidTwoFactorChallenge();
        }

        var user = await dbContext.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                x => x.Id == userId && x.TenantId == tenantId,
                cancellationToken);

        if (user is null || !user.IsActive || !user.TwoFactorEnabled)
        {
            throw InvalidTwoFactorChallenge();
        }

        if (string.IsNullOrEmpty(user.SecurityStamp)
            || !string.Equals(challengeStamp, user.SecurityStamp, StringComparison.Ordinal))
        {
            throw InvalidTwoFactorChallenge();
        }

        // A challenge is issued only after a correct password, but the account can
        // still be locked out by failed password attempts between the two steps.
        // Lockout must cover the second factor too, otherwise a 5-minute challenge
        // allows unlimited six-digit guesses.
        if (await userManager.IsLockedOutAsync(user))
        {
            throw new UnauthorizedException();
        }

        // VerifyTwoFactorAsync can be reached minutes after login; keep the same
        // ordering rule the password path uses (checked after the credential).
        if (_identity.RequireConfirmedEmail && !user.EmailConfirmed)
        {
            throw new ForbiddenException(
                "Email confirmation is required before signing in.",
                "email_not_confirmed");
        }

        var tenant = await FindTenantByIdAsync(user.TenantId, cancellationToken);
        if (tenant is null || !tenant.IsActive)
        {
            throw InvalidTwoFactorChallenge();
        }

        tenantContext.SetTenant(tenant.Id, tenant.Slug);

        if (!string.IsNullOrWhiteSpace(request.RecoveryCode))
        {
            var recovery = await userManager.RedeemTwoFactorRecoveryCodeAsync(user, request.RecoveryCode);
            if (!recovery.Succeeded)
            {
                await userManager.AccessFailedAsync(user);
                throw new UnauthorizedException("Invalid recovery code.", "invalid_two_factor_code");
            }
        }
        else
        {
            var valid = await userManager.VerifyTwoFactorTokenAsync(
                user,
                TokenOptions.DefaultAuthenticatorProvider,
                request.Code ?? string.Empty);

            if (!valid)
            {
                await userManager.AccessFailedAsync(user);
                throw new UnauthorizedException("Invalid authenticator code.", "invalid_two_factor_code");
            }
        }

        EnsureSucceeded(
            await userManager.ResetAccessFailedCountAsync(user),
            "reset the failed access count");

        var role = await GetRoleAsync(user);

        return await IssueTokensAsync(user, role, tenant.Slug, ipAddress, cancellationToken);
    }

    /// <summary>
    /// Issues a fresh access/refresh pair. With single-session enabled the security
    /// stamp is rotated first, which invalidates every access token issued earlier.
    /// </summary>
    private async Task<AuthTokens> IssueTokensAsync(
        AppUser user,
        string role,
        string tenantSlug,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        // Stamp rotation, old-session revocation and the new refresh-token insert
        // are one security state transition. A failure must not leave half of it
        // committed (for example, old access tokens dead but old refresh tokens live).
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        if (_auth.SingleSessionPerUser)
        {
            EnsureSucceeded(
                await userManager.UpdateSecurityStampAsync(user),
                "update the security stamp");

            await refreshTokenManager.RevokeAllForUserAsync(
                user.TenantId,
                user.Id,
                "single_session",
                cancellationToken);
        }

        var accessToken = jwtTokenGenerator.CreateAccessToken(user, role, tenantSlug);
        var (rawToken, _) = refreshTokenManager.Create(user, ipAddress);

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new AuthTokens(accessToken.Value, rawToken, SecondsUntil(accessToken.ExpiresAtUtc));
    }

    private async Task<AppUser> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.TenantId ?? throw new UnauthorizedException();

        var user = await dbContext.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                x => x.Id == currentUser.UserId && x.TenantId == tenantId,
                cancellationToken);

        if (user is null || !user.IsActive)
        {
            throw new UnauthorizedException();
        }

        return user;
    }

    private Task<Tenant?> FindTenantBySlugAsync(string slug, CancellationToken cancellationToken)
    {
        var normalized = TenantSlug.Normalize(slug);
        return dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Slug == normalized, cancellationToken);
    }

    private Task<Tenant?> FindTenantByIdAsync(Guid tenantId, CancellationToken cancellationToken) =>
        dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == tenantId, cancellationToken);

    private Task<AppUser?> FindUserByEmailAsync(
        Guid tenantId,
        string email,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = email.Trim().ToUpperInvariant();

        return dbContext.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                x => x.TenantId == tenantId && x.NormalizedEmail == normalizedEmail,
                cancellationToken);
    }

    private async Task<string> GetRoleAsync(AppUser user)
    {
        var roles = await userManager.GetRolesAsync(user);
        return roles.FirstOrDefault() ?? TenantRoles.Member;
    }

    private async Task VerifyAuthenticatorCodeAsync(AppUser user, string code)
    {
        if (await userManager.IsLockedOutAsync(user))
        {
            throw new UnauthorizedException();
        }

        var valid = await userManager.VerifyTwoFactorTokenAsync(
            user,
            TokenOptions.DefaultAuthenticatorProvider,
            code);

        if (!valid)
        {
            await userManager.AccessFailedAsync(user);
            throw new UnauthorizedException("Invalid authenticator code.", "invalid_two_factor_code");
        }

        EnsureSucceeded(
            await userManager.ResetAccessFailedCountAsync(user),
            "reset the failed access count");
    }

    private int SecondsUntil(DateTimeOffset moment) =>
        Math.Max(1, (int)(moment - timeProvider.GetUtcNow()).TotalSeconds);

    private void VerifyDummyPassword(string password) =>
        _ = userManager.PasswordHasher.VerifyHashedPassword(
            new AppUser(),
            DummyPasswordHash.Value,
            password);

    private static void EnsureSucceeded(IdentityResult result, string operation)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Could not {operation}: {string.Join(" ", result.Errors.Select(x => x.Description))}");
        }
    }

    private static void EnsureFeature(bool enabled)
    {
        if (!enabled)
        {
            throw new FeatureDisabledException();
        }
    }

    private static UnauthorizedException InvalidRefreshToken() =>
        new("Invalid refresh token.", "invalid_refresh_token");

    private static UnauthorizedException InvalidTwoFactorChallenge() =>
        new("Invalid two-factor challenge.", "invalid_two_factor_challenge");

    private static BadRequestException InvalidConfirmationToken() =>
        new("Invalid or expired confirmation token.", "invalid_confirmation_token");
}
