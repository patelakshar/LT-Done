using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

public sealed record PaddleVlExtractionResult(
    bool Success,
    string AlignedText,
    List<List<string>> TableRows,
    List<MergedCellRange> MergedRanges,
    string BackendUsed,
    string? RawOutput = null,
    string? Message = null);

public interface IPaddleVlLocalService
{
    bool IsConfigured { get; }
    string BackendDescription { get; }

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task EnsureRuntimeStartedAsync(CancellationToken cancellationToken = default);

    Task<(bool Success, string Message)> InstallLocalRuntimeAsync(CancellationToken cancellationToken = default);

    void StopManagedServer();

    Task<PaddleVlExtractionResult> EnhanceGridAndAlignedTextAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default);

    Task<PaddleVlExtractionResult> EnhanceImageCropAsync(
        byte[] pngBytes,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default);

    Task<PaddleVlExtractionResult> EnhanceRegionCropAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        double leftPt,
        double bottomPt,
        double rightPt,
        double topPt,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default);

    Task<PaddleVlExtractionResult> ExtractPageAloneAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        UglyToad.PdfPig.Content.Page? cadGeometryPage = null,
        CancellationToken cancellationToken = default) =>
        EnhanceGridAndAlignedTextAsync(pdfFilePath, zeroBasedPageIndex, "Table Recognition:", null, cancellationToken);
}
