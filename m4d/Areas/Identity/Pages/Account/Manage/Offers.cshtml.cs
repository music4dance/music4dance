using m4d.Services;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace m4d.Areas.Identity.Pages.Account.Manage;

/// <summary>
/// The user's offers: partner codes and perks they can claim, and the ones they have. A claimed
/// code stays here, so a user who loses it can come back for it. See
/// architecture/users-admin/offers-and-codes.md.
/// </summary>
public class OffersModel(UserManager<ApplicationUser> userManager, OfferService offers) : PageModel
{
    public List<UserOffer> Offers { get; private set; } = [];

    [TempData]
    public string StatusMessage { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return NotFound($"Unable to load user with ID '{userManager.GetUserId(User)}'.");
        }

        Offers = await offers.OffersForUser(user);
        await offers.MarkViewed(Offers.SelectMany(o => o.Claims).Select(c => c.Claim.Id));

        // The page shows codes: keep it out of every cache
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    public async Task<IActionResult> OnPostClaimAsync(string offerId)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return NotFound($"Unable to load user with ID '{userManager.GetUserId(User)}'.");
        }

        var result = await offers.Claim(user, offerId);
        var audience = (await offers.Offer(offerId))?.AudienceDescription() ?? "premium subscribers";
        StatusMessage = result.Outcome switch
        {
            ClaimOutcome.Claimed => "Here's your code. It's saved here, so you can come back for it any time.",
            ClaimOutcome.AlreadyClaimed => "You already have a code for this offer; it's below.",
            ClaimOutcome.NoneLeft => "Error: Sorry, the last code was just claimed. More arrive with the next batch, so check back.",
            ClaimOutcome.NotEligible => $"Error: This offer is for {audience}.",
            _ => "Error: This offer isn't available any more."
        };
        return RedirectToPage();
    }
}
