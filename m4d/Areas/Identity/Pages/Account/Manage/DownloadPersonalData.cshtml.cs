// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#nullable disable

using m4d.Services;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

using System.Text.Json;

namespace m4d.Areas.Identity.Pages.Account.Manage;

public class DownloadPersonalDataModel : PageModel
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<DownloadPersonalDataModel> _logger;
    private readonly DanceMusicContext _context;
    private readonly OfferService _offers;

    public DownloadPersonalDataModel(
        UserManager<ApplicationUser> userManager,
        ILogger<DownloadPersonalDataModel> logger,
        DanceMusicContext context,
        OfferService offers)
    {
        _userManager = userManager;
        _logger = logger;
        _context = context;
        _offers = offers;
    }

    public IActionResult OnGet()
    {
        return NotFound();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null)
        {
            return NotFound($"Unable to load user with ID '{_userManager.GetUserId(User)}'.");
        }

        _logger.LogInformation("User with ID '{UserId}' asked for their personal data.", _userManager.GetUserId(User));

        // Only include personal data for download
        var personalData = new Dictionary<string, string>();
        var personalDataProps = typeof(ApplicationUser).GetProperties().Where(
                        prop => Attribute.IsDefined(prop, typeof(PersonalDataAttribute)));
        foreach (var p in personalDataProps)
        {
            personalData.Add(p.Name, p.GetValue(user)?.ToString() ?? "null");
        }

        var logins = await _userManager.GetLoginsAsync(user);
        foreach (var l in logins)
        {
            personalData.Add($"{l.LoginProvider} external login provider key", l.ProviderKey);
        }

        personalData.Add($"Authenticator Key", await _userManager.GetAuthenticatorKeyAsync(user));

        // Codes claimed from offers (architecture/users-admin/offers-and-codes.md)
        var claims = await _context.OfferClaims.AsNoTracking()
            .Include(c => c.Offer).Include(c => c.Code)
            .Where(c => c.UserId == user.Id)
            .OrderBy(c => c.ClaimedAt)
            .ToListAsync();
        foreach (var claim in claims)
        {
            // A revoked claim's code may have gone back to the pool and on to someone else
            personalData.Add($"Offer claim {claim.Id}",
                claim.RevokedAt == null
                    ? $"{claim.Offer?.Name}: code {claim.Code?.Code ?? "(none)"}, claimed {claim.ClaimedAt:O}"
                    : $"{claim.Offer?.Name}: claimed {claim.ClaimedAt:O}, revoked {claim.RevokedAt:O}");
        }

        // The download shows the codes, so it counts as seeing them: a seen code never goes back
        // to the pool
        await _offers.MarkViewed(claims.Where(c => c.RevokedAt == null && c.Code != null).Select(c => c.Id));

        Response.Headers.Append("Content-Disposition", "attachment; filename=PersonalData.json");
        return new FileContentResult(JsonSerializer.SerializeToUtf8Bytes(personalData), "application/json");
    }
}
