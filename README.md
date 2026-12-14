# LT-Done (`PdfSolverMvc`) — Engineering PDF & CAD Table Extraction Platform

An all-in-one **.NET 11 ASP.NET Core MVC** web application built to extract complex engineering PDFs (Piping Material Specifications, API 610 datasheets, multi-panel A1/A0 CAD drawings, revision markups, and scanned tables) into structured CSV, formatted Excel workbooks with embedded images, and Markdown tables — **no Python required, zero external database setup, runs immediately after clone.**

---

## System Architecture Flowchart

```mermaid
flowchart TD
    A["Upload Engineering PDFs (Single or Batch <= 100 MB)"] --> B{"Select Extraction Mode"}

    B -->|"Mode 1: Local PDF Only (NativeOnly)"| C["Unified Local Engine (PDF_Mangal + Image Extractor)"]
    B -->|"Mode 2: Smart Hybrid Auto (TokenSaver)"| D["Local Grid / OpenCV / PaddleOCR + Gemini Fallback"]
    B -->|"Mode 3: Gemini AI Only"| E["Gemini Vision AI (Every Page)"]
    B -->|"Mode 4: PaddleOCR-VL-1.8 Only"| F["Local VLM (llama-server GGUF)"]

    C --> C1["PdfPig Digital Glyphs + Vector Segments + Annots"]
    C1 --> C2["VisualWordBuilder + StrikeDetector (~~deleted~~)"]
    C2 --> C3{"Page Structure Classifier"}

    C3 -->|"API-610 Form (1..N rows)"| C4["Api610DatasheetExtractor"]
    C3 -->|"Full Bounded 2D Grid"| C5["Vector2DGridExtractor (Per-Band Columns)"]
    C3 -->|"Twin Ledger Panels / Mixed Blocks"| C6["XY-Cut Spatial Regions + Two-Zone Splitter"]
    C3 -->|"Scanned / Corrupt Font / Garbled"| C7["Split Best-of-3 OCR Router"]

    C7 --> C7a["Bordered Scans -> OpenCV Cell Crop -> PaddleOCR Rec-Only"]
    C7 --> C7b["Borderless Scans -> PaddleOCR Det + Rec"]
    C7 --> C7c["Complex Tables -> Cropped PaddleOCR-VL-1.8 GGUF (OTSL)"]
    C7 --> C7d["Forms / Handwriting -> Chandra OCR-2 (Ollama)"]

    C4 & C5 & C6 & C7a & C7b & C7c & C7d --> G["WordConservationGate + PageQualityAuditor (0-100 Score)"]
    D & E & F --> G

    G --> H["AlignmentGuard (Row/Col Shift & Header Repair)"]
    H --> I["Embedded Photo & Logo Extraction + Cell Anchoring"]
    I --> J["AutonomousSelfLearner + SQLite CorrectionMemory"]
    J --> K["Interactive Review UI + Exports (.csv, .xlsx, .md, .json)"]
```

---

## Local 2D Anti-Misalignment Pipeline

```mermaid
flowchart LR
    P["Page Vectors (HSeg x VSeg) + VisualWords"] --> S{"CrossesTextMidBand Check"}
    S -->|"Real Table Line"| H1["Keep Horizontal Rule"]
    S -->|"Text Strike Line"| H2["Mark ~~Struck~~ Span"]
    H1 --> R{"2D Bounding Validation"}
    R -->|"Clipped Prose / Unruled Frame"| XY["XY-Cut Splitter + ShouldAllowVerticalSplit"]
    R -->|"True Closed Grid (Smashing == 0)"| G2D["Per-Band Active Vertical Columns"]
    XY -->|"Unified Wide Table (Inner Rule Crosses splitX)"| KR["Preserve Single Unified Row"]
    XY -->|"Independent Side-by-Side Tables"| SP["Extract Each Panel Block Separately"]
    KR & SP & G2D --> CA["Compact Matrix Anchor Re-Split (5-Char Codes / Dense Values)"]
    CA --> AG["AlignmentGuard + Header Normalization"]
```

---

## Key Capabilities

- **Piping Material Specifications (PMS) & Branch Matrices:** Separates multi-page class indexes (34+ columns), `Design limits` pressure/temperature tables, borderless 15–22 column branch matrices, `Table of schedules`, and twin side-by-side ledger tables without Left/Right row collisions or column collapses.
- **API-610 & Twin-Panel Engineering Datasheets:** Handles numbered `1..N` form gutters across multi-page continuations with left/right parameter alignment.
- **Strikethrough & Revision Audit (`~~old~~ new`):** Detects vector strikes, slanted red/blue CAD strike strokes, `/StrikeOut` PDF annotations, and OpenCV HSV/dark pen lines (`StruckCellsMask`), supporting both **Audit CSV/Excel** and **Exclude Crossed-Out (`excludeStruck=true`)** clean exports.
- **CAD Multi-Panel Drawings:** Supports A1/A0 engineering drawings (`TIE IN DETAILS`, `ALLOWABLE LOADS`, `Cable Tray`, `BILL OF MATERIAL`, `GENERAL NOTES`, `TITLE BLOCK`) with vector border + cropped PaddleOCR + VLM OTSL cell fusion.
- **Autonomous Self-Learning & SQLite Correction Memory:** Automatically learns safe alphabetic OCR consensus fixes and header repairs across pages, persists them in SQLite (`pdfsolver.db`), and learns from user inline edits while ignoring numeric values and tag IDs (`TIE-004`, `31008N`).
- **Embedded Logos & Technical Photos:** Extracts PNG logos/sketches from PDFs and embeds them inside the corresponding Excel `.xlsx` cell coordinates without inserting `[IMG:]` clutter into table text.

---

## Extraction Modes

| Mode | Enum / UI Label | Pipeline & Engines | Offline? |
| :--- | :--- | :--- | :--- |
| **Mode 1 (`NativeOnly`)** | `3) Local PDF Only (Unified 2D + Strike + Self-Learning OCR)` | Merged unified local engine: `Vector2DGridExtractor`, `Api610DatasheetExtractor`, `XY-Cut`, `Two-Zone`, `AlignmentGuard`, `Split PaddleOCR`, `OpenCvSharp4`, `Poppler`, `AutonomousSelfLearner`, optional local `VL-1.8` & `Chandra`, plus embedded images. | Yes |
| **Mode 2 (`TokenSaver`)** | `1) Smart Hybrid Auto (Unified Local + Gemini Token Saver)` *(Default)* | Runs local extraction + OpenCV + Poppler + PaddleOCR first; calls Google Gemini Vision only when a page fails local word/quality verification. | Only for fallback pages |
| **Mode 3 (`FullAi`)** | `2) Gemini AI Only (Every Page)` | Sends every page directly to Google Gemini Vision AI. | No (API key required) |
| **Mode 4 (`PaddleVlOnly`)** | `4) PaddleOCR-VL-1.8 GGUF Only (Local VLM + Correction Memory)` | Runs local `PaddleOCR-VL-1.8-GGUF` (`llama-server`) across every page + SQLite `CorrectionMemory`. | Yes (after 1-time VLM install) |

---

## Quick Start

### Prerequisites
- **[.NET 11 SDK](https://dotnet.microsoft.com/download)** (`11.0.100` or newer)

### 1. Clone & Build
```bash
git clone https://github.com/patelakshar/LT-Done.git
cd LT-Done
dotnet restore PdfSolverMvc.sln
```

### 2. Run the Web App
```bash
dotnet run --project PdfSolverMvc
```
Open **https://localhost:56199** (or **http://localhost:56200**).
On first startup the app automatically creates SQLite (`pdfsolver.db`), runs schema migrations, creates `UploadedPdfs/` and `PdfPageJsonResponses/`, and seeds default Correction Memory rules.

### 3. Run All Automated Tests
```bash
dotnet test PdfSolverMvc.sln
```
Covers **93 xUnit tests** (Vector 2D grid, XY-Cut & twin-ledger separation, API-610 datasheets, strikethrough & OTSL parsing, OpenCV preprocessing, CAD drawings, Poppler audits, autonomous self-learning, live engine status endpoints, SQLite schema/memory, and CSV/Excel/Markdown exports).

---

## Live Engine Status & 1-Click Install (Inside Web UI)

Click **AI Engine** in the top navigation bar at any time to check what is installed and **live-running** on your machine (`/Pdf/EngineStatus`) and install/start optional engines with 1 click:

| Engine | Out-of-the-Box Status | 1-Click Setup in **AI Engine** Modal |
| :--- | :--- | :--- |
| **Local 2D + Strike + Self-Learning** | `Running (Built-in)` | Built-in (`PdfPig` + `AlignmentGuard` + `AutonomousSelfLearner`) — zero install needed |
| **Classic `PaddleOCR` (`Sdcb.PaddleOCR`)** | `Running (Offline NuGet)` | Auto-restores via NuGet — works offline immediately after `git clone` |
| **`OpenCvSharp4` + `Poppler`** | `OpenCV Ready` (`Poppler Optional`) | OpenCV included via NuGet; optional `brew install poppler` (macOS) or Poppler `bin/` on `PATH` |
| **`PaddleOCR-VL-1.8-GGUF` (`:8118`)** | `Not Installed` / `Installed (Stopped)` / `Running (:8118)` | Click **1-Click Install (~1.7 GB)** (downloads weights + `llama-server` into `Models/` & `Tools/`) or **Start Engine** |
| **`Chandra OCR-2` (`:11434` / `:8000`)** | Auto-detects Ollama or `chandra_vllm` | Click **1-Click Pull via Ollama** (when [Ollama](https://ollama.com) is installed) to pull `ahmgam/chandra-ocr-2:q3` |
| **Cloud Gemini API** | `Configured` / `Not Configured` | Reads private keys from `PdfSolverMvc/appsettings.Development.json` (gitignored) |

All NuGet dependencies (`UglyToad.PdfPig`, `OpenCvSharp4`, `Sdcb.PaddleOCR`, `PDFtoImage`, `SkiaSharp`, EF Core SQLite) restore and run locally out of the box. Large model weights are excluded from Git (>100 MB limit) and optional:

1. **Built-In `PaddleOCR-VL-1.8-GGUF` (`llama-server`):** Open the app → click **AI Engine** → click **1-Click Install (~1.7 GB)** (downloads weights & `llama-server` into `PdfSolverMvc/Models/PaddleOCR-VL-1.8-GGUF/` and `PdfSolverMvc/Tools/llama.cpp/`, auto-starting on `http://127.0.0.1:8118/v1`), or click **Start Engine** if already installed.
2. **Optional `Chandra OCR-2` (`Ollama` or `chandra_vllm`):** Install [Ollama](https://ollama.com) and click **1-Click Pull via Ollama** inside **AI Engine** (or run `ollama pull ahmgam/chandra-ocr-2:q3` manually). Auto-detected on `http://127.0.0.1:11434` (or `chandra_vllm` on `http://127.0.0.1:8000/v1`).
3. **Optional Google Gemini Cloud AI**: Create `PdfSolverMvc/appsettings.Development.json` *(gitignored)*:
   ```json
   {
     "Gemini": {
       "Enabled": true,
       "ApiKeys": [ "YOUR_GEMINI_API_KEY" ],
       "Model": "gemini-3.8-flash",
       "FallbackModel": "gemini-3.5-flash",
       "FallbackModels": [ "gemini-3.5-flash", "gemini-3-flash-preview" ]
     }
   }
   ```
4. **Optional Poppler (`pdftotext`)**: `brew install poppler` (macOS) or add Poppler `bin/` to `PATH` (Windows) for extra word-coverage cross-checks.

---

## Project Structure

```text
LT-Done/
├── PdfSolverMvc.sln                            # .NET 11 solution (Web App + Unified Engine + Tests)
├── README.md                                   # Documentation & architecture flowcharts
├── .gitignore                                  # Excludes build outputs, SQLite DB, secrets & GGUF models
├── PDF_Mangal/                                 # Unified PDF extraction library (used by Local PDF Only)
│   ├── Local/
│   │   ├── AlignmentGuard.cs                   # Leading-empty row shift & phantom column repair
│   │   ├── Api610DatasheetExtractor.cs         # Numbered 2-panel API-610 datasheet extractor
│   │   ├── CadPanelHelper.cs                   # Multi-panel CAD drawing region detector
│   │   ├── OpenCvFastAnalyzer.cs               # Fast HSV red/blue/black strike & grid analyzer
│   │   ├── PageQualityAuditor.cs               # Page quality scoring (0-100) & anomaly flags
│   │   ├── PdfHealthInspector.cs               # Font/CID corruption & scan triage
│   │   ├── PopplerBatchAuditor.cs              # Batched pdftotext word audit
│   │   ├── StrikeDetector.cs                   # Vector, annotation & pixel strikethrough detector
│   │   ├── Vector2DGridExtractor.cs            # 2D Grid, XY-Cut, Two-Zone & Compact Matrix engine
│   │   ├── VisualWordBuilder.cs                # Visual (Y, X) word reconstruction + vector symbols
│   │   └── WordConservationGate.cs             # Source-to-output word conservation verifier
│   ├── Paddle/
│   │   ├── PaddleSplitOcrEngine.cs             # Crop Rec-Only & Det+Rec PaddleOCR engine
│   │   ├── PaddleVlClient.cs                   # PaddleOCR-VL-1.8-GGUF OTSL client
│   │   └── StructuredTableParser.cs            # OTSL / HTML / Markdown table parser
│   ├── Chandra/
│   │   └── ChandraClient.cs                    # Chandra OCR-2 (Ollama / vLLM) client
│   └── Pipeline/
│       ├── AutonomousSelfLearner.cs            # Stage-upgrade & consensus self-learning rule engine
│       ├── CorrectionApplier.cs                # Applies CorrectionMemory rules pre/post-export
│       ├── OutputExporter.cs                   # .xlsx, .csv, .md, and .audit.json exporter
│       ├── SplitBestOf3RegionExtractor.cs      # Split region & sub-panel fusion router
│       └── UnifiedPdfExtractor.cs              # Parallel orchestrator & Best-of-3 page pipeline
├── PdfSolverMvc/                               # ASP.NET Core MVC web app
│   ├── Program.cs                              # DI registration, SQLite setup & rule seeding
│   ├── appsettings.json                        # Safe default configuration (no API keys committed)
│   ├── Controllers/PdfController.cs            # Upload, Index, Details, Exports, Inline Edits, Rules
│   ├── Data/AppDbContext.cs                    # Entity Framework Core SQLite context
│   ├── Models/                                 # ExtractionMode, PdfDocumentRecord, CorrectionRule
│   ├── Services/                               # PdfExtractionService, PdfMangalService, Exports, Memory
│   └── Views/                                  # Bootstrap 5 views (Upload, Index, Details, AI Engine)
└── PdfSolverMvc.Tests/                         # 93 xUnit integration & unit tests
```

---

## Companion Standalone Tool

The standalone CLI + Web extraction engine without MVC database dependencies lives in the companion repository **[PDF_AP](https://github.com/patelakshar/PDF_AP)**.
