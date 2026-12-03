using System.Text;

using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Controllers;

/// <summary>
/// Admin pages for offers: partner codes and perks that subscribers claim from their account's
/// Offers page. Upload a partner's codes, see who has which, and manage batches. See
/// architecture/users-admin/offers-and-codes.md.
/// </summary>
[Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
public class OffersController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<OffersController> logger,
    ServiceHealthManager serviceHealth, OfferService offers)
    : DanceMusicController(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Offers
    public async Task<ActionResult> Index(string message = null, string error = null)
    {
        return View(new OffersIndexModel { Offers = await offers.Summaries(), Message = message, Error = error });
    }

    //
    // GET: /Offers/Create
    public async Task<ActionResult> Create()
    {
        return View("Edit", new OfferEditModel
        {
            Offer = new Offer { Eligibility = OfferEligibilityRule.PaidSubscriber, Status = OfferStatus.Draft },
            Create = true,
            Partners = await offers.PartnerClients()
        });
    }

    //
    // GET: /Offers/Edit/danzq-3-month
    public async Task<ActionResult> Edit(string id)
    {
        var offer = await offers.Offer(id);
        if (offer == null)
        {
            return NotFound();
        }

        return View(new OfferEditModel { Offer = offer, Partners = await offers.PartnerClients() });
    }

    //
    // POST: /Offers/Save
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Save(Offer offer, bool create = false)
    {
        try
        {
            var saved = await offers.SaveOffer(offer, create, UserName);
            return RedirectToAction(nameof(Details), new { id = saved.Id, message = create ? "Added the offer." : "Saved the offer." });
        }
        catch (OfferException ex)
        {
            return View("Edit", new OfferEditModel
            {
                Offer = offer,
                Create = create,
                Partners = await offers.PartnerClients(),
                Error = ex.Message
            });
        }
    }

    //
    // GET: /Offers/Details/danzq-3-month
    public async Task<ActionResult> Details(string id, string message = null, string error = null)
    {
        var offer = await offers.Offer(id);
        if (offer == null)
        {
            return NotFound();
        }

        // The stored id from here on: the lookup ignores case, the comparisons below don't
        id = offer.Id;
        var batches = await offers.Batches(id);
        var summary = (await offers.Summaries()).FirstOrDefault(s => s.Offer.Id == id);
        Response.Headers.CacheControl = "no-store";
        return View(new OfferDetailsModel
        {
            Offer = offer,
            Counts = summary?.Counts ?? new OfferCounts(0, 0, 0, 0, 0, 0, 0),
            Batches = batches,
            Codes = await offers.Codes(id),
            EligibleUnclaimed = await offers.EligibleUnclaimed(id),
            Today = offers.Today,
            Message = message,
            Error = error
        });
    }

    //
    // GET: /Offers/Upload/danzq-3-month
    public async Task<ActionResult> Upload(string id)
    {
        var offer = await offers.Offer(id);
        if (offer == null)
        {
            return NotFound();
        }

        return View(new OfferUploadModel { Offer = offer, Batches = await BatchNames(id) });
    }

    //
    // POST: /Offers/Upload/danzq-3-month
    // Without confirm, shows what would be added; with it, adds the codes.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [ActionName("Upload")]
    public async Task<ActionResult> UploadPost(string id, string text, string batch, DateOnly? defaultExpiry,
        bool confirm = false)
    {
        var offer = await offers.Offer(id);
        if (offer == null)
        {
            return NotFound();
        }

        var model = new OfferUploadModel
        {
            Offer = offer,
            Text = text,
            Batch = batch,
            DefaultExpiry = defaultExpiry,
            Batches = await BatchNames(id)
        };

        if (string.IsNullOrWhiteSpace(batch))
        {
            model.Error = "Give the batch a name, such as 2027-Q1.";
            return View("Upload", model);
        }

        if (!confirm)
        {
            model.Preview = await offers.PreviewUpload(id, text, defaultExpiry);
            return View("Upload", model);
        }

        try
        {
            var result = await offers.Upload(id, text, batch, defaultExpiry, UserName);
            return RedirectToAction(nameof(Details), new
            {
                id,
                message = $"Added {result.Added.Count} codes to batch {batch.Trim()}" +
                    (result.Duplicates.Count + result.Invalid.Count > 0
                        ? $" (skipped {result.Duplicates.Count} duplicates and {result.Invalid.Count} invalid lines)."
                        : ".")
            });
        }
        catch (OfferException ex)
        {
            model.Error = ex.Message;
            return View("Upload", model);
        }
    }

    //
    // POST: /Offers/SetBatchExpiry
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> SetBatchExpiry(string id, string batch, DateOnly? expiresAt)
    {
        var count = await offers.SetBatchExpiry(id, batch, expiresAt);
        Logger.LogInformation("Offer {Offer}: {User} set batch {Batch} to expire {Expires}", id, UserName, batch, expiresAt);
        return Back(id, $"Batch {batch}: {count} codes now " +
            (expiresAt == null ? "never expire." : $"expire after {expiresAt:yyyy-MM-dd}."));
    }

    //
    // POST: /Offers/RetireBatch
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> RetireBatch(string id, string batch)
    {
        var count = await offers.RetireBatch(id, batch);
        Logger.LogInformation("Offer {Offer}: {User} retired batch {Batch} ({Count} codes)", id, UserName, batch, count);
        return Back(id, $"Batch {batch}: voided {count} unclaimed codes. Claimed codes are unchanged.");
    }

    //
    // POST: /Offers/VoidCode
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> VoidCode(string id, int codeId)
    {
        try
        {
            await offers.VoidCode(codeId);
            Logger.LogInformation("Offer {Offer}: {User} voided code {CodeId}", id, UserName, codeId);
            return Back(id, "Voided the code.");
        }
        catch (OfferException ex)
        {
            return Back(id, error: ex.Message);
        }
    }

    //
    // POST: /Offers/RevokeClaim
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> RevokeClaim(string id, int claimId, string note)
    {
        try
        {
            var claim = await offers.RevokeClaim(claimId, UserName, note);
            Logger.LogInformation("Offer {Offer}: {User} revoked claim {Claim}", id, UserName, claimId);
            return Back(id, claim.Code?.Status == OfferCodeStatus.Available
                ? "Revoked the claim. The user had never seen the code, so it's back in the pool."
                : "Revoked the claim. The user had seen the code, so it's voided.");
        }
        catch (OfferException ex)
        {
            return Back(id, error: ex.Message);
        }
    }

    //
    // POST: /Offers/Give
    // Gives a code to a user by hand, whatever their eligibility
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> Give(string id, string userName, string note)
    {
        var name = userName?.Trim();
        var user = string.IsNullOrEmpty(name)
            ? null
            : await UserManager.FindByNameAsync(name) ?? await UserManager.FindByEmailAsync(name);
        if (user == null)
        {
            return Back(id, error: $"No account named {userName}.");
        }

        var result = await offers.Give(id, user, UserName, note);
        return result.Outcome == ClaimOutcome.Claimed
            ? Back(id, $"Gave {user.UserName} a code. They'll see it on their Offers page (/Identity/Account/Manage/Offers).")
            : Back(id, error: result.Outcome == ClaimOutcome.NoneLeft ? "There are no codes left to give." : "Couldn't give a code.");
    }

    //
    // GET: /Offers/Export/danzq-3-month?batch=2027-Q1
    // The batch's codes as CSV, without who claimed them
    public async Task<ActionResult> Export(string id, string batch = null)
    {
        var csv = await offers.ExportBatch(id, batch);
        var name = string.Join("-", new[] { id, batch }.Where(s => !string.IsNullOrEmpty(s)))
            .Replace(' ', '-');
        Response.Headers.CacheControl = "no-store";
        return File(Encoding.UTF8.GetBytes(csv), "text/csv", $"{name}.csv");
    }

    private async Task<List<string>> BatchNames(string id) =>
        [.. (await offers.Batches(id)).Select(b => b.Batch)];

    private RedirectToActionResult Back(string id, string message = null, string error = null) =>
        RedirectToAction(nameof(Details), new { id, message, error });
}
