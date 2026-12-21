using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.KeyGen.Domain.Models;
using MrWhoOidc.KeyGen.Domain.Services;
using MrWhoOidc.KeyGen.Persistence;
using MrWhoOidc.KeyGen.Security;

namespace MrWhoOidc.KeyGen.Pages.KeyGeneration;

public class DetailsModel : PageModel
{
    private readonly KeyGenDbContext _context;
    private readonly IKeyGenerationService _keyGenerationService;
    private readonly ILogger<DetailsModel> _logger;

    public DetailsModel(
        KeyGenDbContext context,
        IKeyGenerationService keyGenerationService,
        ILogger<DetailsModel> logger)
    {
        _context = context;
        _keyGenerationService = keyGenerationService;
        _logger = logger;
    }

    public KeyPairMetadata? Key { get; set; }
    public List<KeyDownloadRecord> DownloadRecords { get; set; } = new();

    [TempData]
    public string? SuccessMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public async Task<IActionResult> OnGetAsync(string kid)
    {
        // Fetch key metadata
        Key = await _context.KeyPairMetadata
            .FirstOrDefaultAsync(k => k.Kid == kid);

        if (Key == null)
        {
            return Page();
        }

        // Fetch download records. SQLite cannot ORDER BY a DateTimeOffset column, so sort in memory
        // (same approach as the List pages).
        var records = await _context.KeyDownloadRecords
            .Where(r => r.KeyPairMetadataId == Key.Id)
            .ToListAsync();
        DownloadRecords = records
            .OrderByDescending(r => r.DownloadedAt)
            .ToList();

        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(string kid)
    {
        try
        {
            var revokedBy = IssuerIdentity.Describe(User);
            var success = await _keyGenerationService.RevokeKeyAsync(kid, revokedBy);

            if (success)
            {
                SuccessMessage = $"Key {kid} has been revoked successfully.";
                _logger.LogInformation("Key {Kid} revoked from details page by {RevokedBy}", kid, revokedBy);
            }
            else
            {
                ErrorMessage = $"Key {kid} not found.";
                _logger.LogWarning("Attempted to revoke non-existent key {Kid} from details page", kid);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "An error occurred while revoking the key.";
            _logger.LogError(ex, "Error revoking key {Kid} from details page", kid);
        }

        return RedirectToPage(new { kid });
    }
}
