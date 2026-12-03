using m4d.Services;

namespace m4d.ViewModels;

public class OffersIndexModel
{
    public List<OfferSummary> Offers { get; set; }
    public string Message { get; set; }
    public string Error { get; set; }
}

public class OfferEditModel
{
    public Offer Offer { get; set; }
    public bool Create { get; set; }
    public List<PartnerClient> Partners { get; set; }
    public string Error { get; set; }
}

public class OfferDetailsModel
{
    public Offer Offer { get; set; }
    public OfferCounts Counts { get; set; }
    public List<BatchSummary> Batches { get; set; }
    public List<OfferCode> Codes { get; set; }
    public List<ApplicationUser> EligibleUnclaimed { get; set; }
    public DateOnly Today { get; set; }
    public string Message { get; set; }
    public string Error { get; set; }
}

public class OfferUploadModel
{
    public Offer Offer { get; set; }
    public string Text { get; set; }
    public string Batch { get; set; }
    public DateOnly? DefaultExpiry { get; set; }
    public UploadPreview Preview { get; set; }
    public List<string> Batches { get; set; }
    public string Error { get; set; }
}
