namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1,    // Unified Local PDF extraction: 2D Vector Grid, XY-Cut, API-610, Strike Detection, AlignmentGuard, Self-Learning, Poppler & Local OCR
    TokenSaver = 2,    // Local unified extraction first, with Gemini fallback on complex pages when configured
    FullAi = 3,        // Gemini on every page; error if no key is configured
    PaddleVlOnly = 4   // Local PaddleOCR-VL-1.8-GGUF VLM alone on every page (+ Correction Memory)
}
