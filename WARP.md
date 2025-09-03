# WARP.md

This file provides guidance to WARP (warp.dev) when working with code in this repository.

## Project Overview

ActIngest is a .NET 8 C# application that ingests JSON data (originally CSV), generates vector embeddings using Azure OpenAI, and uploads documents to Azure AI Search for Retrieval Augmented Generation (RAG) scenarios. The system aggregates multiple data rows into single documents to overcome the "top N documents only" retrieval limitation in chat experiences.

## Common Development Commands

### Build the Project
```bash
# Release build (recommended for performance)
dotnet build -c Release

# Debug build
dotnet build
```

### Run the Application
```bash
# Run ingestion with default settings
dotnet run -c Release

# Run with command-line overrides
dotnet run -c Release -- -b 8 -rpd 750 -m 10000
dotnet run -c Release -- --json-path "path/to/data.json"
dotnet run -c Release -- --batch-size 16 --rows-per-document 500 --max-rows 5000

# Generate theft/recovery statistics report
dotnet run -c Release -- -report
dotnet run -c Release -- -report -json "path/to/data.json"
```

### Run Tests
```bash
# No formal test suite currently exists
# TestSearch.cs contains a standalone search validation utility
```

## Architecture & Key Components

### Core Processing Flow
The application follows a pipeline architecture:
1. **Configuration Loading** (`AppSettings.cs`) - Loads from appsettings.json, environment variables, and command-line args
2. **Embedding Detection** - Probes Azure OpenAI to determine vector dimensions automatically  
3. **Data Ingestion** (`Program.cs`) - Reads JSON, aggregates rows, generates embeddings, uploads to Azure AI Search
4. **Index Management** - Creates/updates Azure AI Search index with vector and semantic configurations

### Document Aggregation Strategy
- Multiple JSON records are combined into single search documents (controlled by `RowsPerDocument` setting)
- Each document contains:
  - `content`: Natural language representation for search/embedding
  - `rows_json`: Original JSON array of aggregated rows for grounding
  - Metadata: `groupIndex`, `rowStart`, `rowEnd`, `documentRowCount`

### Key Classes

**`AppSettings`** (Models/AppSettings.cs)
- Configuration management with hierarchical loading (JSON → env vars → CLI)
- Validates required Azure endpoints and credentials
- Provides sensible defaults for optional parameters

**`Program`** (Program.cs)
- Main ingestion pipeline in `RunIngestionAsync()`
- Batch processing with retry logic for embeddings
- Creates summary documents for better LLM understanding
- Report generation mode for analytics (`GenerateTheftRecoveryReport()`)

### Azure AI Search Index Schema
The index includes these core fields:
- `id`: Unique document identifier  
- `content`: Searchable text with semantic configuration
- `contentVector`: HNSW vector field for similarity search
- `source`: File path reference
- `rows_json`: Non-searchable JSON containing raw aggregated rows
- Grouping metadata fields for tracking aggregation

## Configuration

### Required Settings
Configure via `appsettings.json` (ignored by git) or environment variables:
```json
{
  "AzureOpenAI": {
    "Endpoint": "https://your-openai.cognitiveservices.azure.com",
    "ApiKey": "<key>",
    "EmbeddingsDeployment": "text-embedding-ada-002"
  },
  "AzureSearch": {
    "Endpoint": "https://your-search.search.windows.net", 
    "AdminKey": "<key>",
    "IndexName": "autotheft-index"
  },
  "Ingest": {
    "JsonPath": "marc_export.json",
    "BatchSize": 16,
    "RowsPerDocument": 500
  }
}
```

### Environment Variable Mapping
- `AZURE_OPENAI_ENDPOINT` → AzureOpenAI:Endpoint
- `AZURE_OPENAI_API_KEY` → AzureOpenAI:ApiKey  
- `AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT` → AzureOpenAI:EmbeddingsDeployment
- `AZURE_SEARCH_ENDPOINT` → AzureSearch:Endpoint
- `AZURE_SEARCH_ADMIN_KEY` → AzureSearch:AdminKey
- `JSON_PATH` → Ingest:JsonPath
- `BATCH_SIZE` → Ingest:BatchSize
- `ROWS_PER_DOCUMENT` → Ingest:RowsPerDocument

## Key Implementation Details

### Embedding Generation
- Uses Azure OpenAI REST API directly (not SDK)
- Automatic retry with exponential backoff for rate limiting
- Truncates content to `MaxContentChars` (default 12000) before embedding
- Batches multiple documents per embedding API call for efficiency

### Data Processing
- Builds semantic-friendly content representation from JSON fields
- Special handling for vehicle theft data (make, model, year, location, recovery status)
- Creates summary documents for common queries (most stolen vehicles, locations, years)
- Sanitizes field names for Azure AI Search compatibility

### Report Generation
- `-report` flag generates markdown/HTML/Excel analytics
- Aggregates statistics by location, vehicle type, recovery rates
- Outputs to `reports/` directory

## Performance Considerations

- **BatchSize**: Controls documents per API call (default 16). Lower if hitting rate limits.
- **RowsPerDocument**: Key tuning parameter (default 500). Higher = fewer documents but larger content.
- **MaxContentChars**: Prevents excessive token usage (default 12000 chars).
- For large datasets, use `--max-rows` to process incrementally.

## Security Notes

- Never commit `appsettings.json` with real keys (gitignored)
- Use `appsettings.local.json` for local overrides (also gitignored)
- Configuration printer masks sensitive values in console output
