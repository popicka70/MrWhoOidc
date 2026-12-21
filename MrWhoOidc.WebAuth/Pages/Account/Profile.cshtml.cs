using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.Auth.Models.Delegation;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.WebAuth.Services;
using System.Security.Claims;

namespace MrWhoOidc.WebAuth.Pages.Account;

[Authorize]
public class ProfileModel(
    AuthDbContext db,
    IEffectiveAccessContextAccessor _contextAccessor,
    IUserAccountProvisioner accountProvisioner,
    IOpSessionService opSessions) : PageModel
{
    [BindProperty]
    public ProfileInput Input { get; set; } = new();

    public string Username { get; private set; } = string.Empty;
    public string? TenantName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string? SuccessMessage { get; private set; }

    public async Task OnGetAsync()
    {
        var user = await GetCurrentUserAsync();
        if (user is null) return;

        Username = user.Username;
        CreatedAt = user.CreatedAt;

        Input.Name = user.Name ?? string.Empty;
        Input.Email = user.Email ?? string.Empty;

        // Get tenant name
        var tenant = await db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == user.TenantId);
        TenantName = tenant?.Name;
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var accessContext = await _contextAccessor.GetContextAsync().ConfigureAwait(false);
        if (accessContext.Kind == AccessContextKind.DelegatedAccess)
        {
            return Forbid();
        }

        var user = await GetCurrentUserAsync(tracked: true);
        if (user is null) return RedirectToPage("/Login", new { returnUrl = Url.Page("/Account/Profile") });

        if (!ModelState.IsValid)
        {
            Username = user.Username;
            CreatedAt = user.CreatedAt;
            var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == user.TenantId);
            TenantName = tenant?.Name;
            return Page();
        }

        // Changing the email address hands over password reset and account recovery, so it needs a recent
        // sign-in rather than just a session (which may be stolen or left open).
        if (!string.Equals(user.Email, Input.Email, StringComparison.Ordinal) && !RecentAuthentication.IsRecent(HttpContext))
        {
            return RedirectToPage("/Login", new { ReturnUrl = (Request.PathBase + Request.Path).Value });
        }

        // Check for duplicate email in same tenant
        var normalizedEmail = EmailNormalizer.NormalizeForLookup(Input.Email);
        var emailExists = await db.Users
            .AnyAsync(u => u.NormalizedEmail == normalizedEmail
                            && u.TenantId == user.TenantId
                            && u.Id != user.Id)
            // Account pages resolve the global account by email, so an address owned by another account
            // would hand that account (MFA, password) to this user.
            || await accountProvisioner.FindConflictingAccountAsync(user, null, Input.Email, HttpContext.RequestAborted) is not null;

        if (emailExists)
        {
            ModelState.AddModelError("Input.Email", "This email is already in use by another user.");
            Username = user.Username;
            CreatedAt = user.CreatedAt;
            var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == user.TenantId);
            TenantName = tenant?.Name;
            return Page();
        }

        // Update user
        bool emailChanged = user.Email != Input.Email;

        user.Name = Input.Name;
        user.Email = Input.Email;
        user.NormalizedEmail = normalizedEmail;

        // If email changed, mark as unverified
        if (emailChanged)
        {
            user.EmailVerified = false;
            user.EmailVerifiedAt = null;

            // H5: rotate the security stamp on the linked UserAccount (UserAccountId when set, else legacy User.Id)
            // so existing auth cookies are invalidated on their next request.
            var accountId = user.UserAccountId ?? user.Id;
            var account = await db.UserAccounts.FirstOrDefaultAsync(a => a.Id == accountId);
            if (account is not null)
            {
                account.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                // F1: the server-side OP sessions of the account end as well.
                await opSessions.RevokeForAccountAsync(account.Id, "the e-mail address changed", HttpContext.RequestAborted);
            }
        }

        await db.SaveChangesAsync();

        SuccessMessage = emailChanged
            ? "Profile updated. Please verify your new email address."
            : "Profile updated successfully.";

        return RedirectToPage();
    }

    private async Task<User?> GetCurrentUserAsync(bool tracked = false)
    {
        var context = await _contextAccessor.GetContextAsync().ConfigureAwait(false);

        if (context.Kind == AccessContextKind.DelegatedAccess)
        {
            return null;
        }

        // The subject is the user being represented. Under an impersonation or assistance overlay the actor is
        // the administrator/helper, so resolving the actor would edit the wrong account. Normal access has
        // actor == subject. Tenant support access has no user subject.
        var subjectAccountId = context.SubjectUserAccountId;
        if (subjectAccountId == Guid.Empty)
        {
            return null;
        }

        var subjectQuery = db.Users.Where(u => u.UserAccountId == subjectAccountId || u.Id == subjectAccountId);
        if (!tracked) subjectQuery = subjectQuery.AsNoTracking();
        return await subjectQuery.FirstOrDefaultAsync();
    }

    public sealed class ProfileInput
    {
        [Required, MaxLength(200)]
        [Display(Name = "Full Name")]
        public string Name { get; set; } = string.Empty;

        [Required, EmailAddress, MaxLength(256)]
        [Display(Name = "Email Address")]
        public string Email { get; set; } = string.Empty;
    }
}
