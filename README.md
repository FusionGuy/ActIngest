# ActIngest: CSV → Azure AI Search Vector Index (.NET 8 / C#)

> Security notice
> The appsettings.json file is required for local development and contains sensitive keys and endpoints. It is ignored by git (see .gitignore). Never commit real secrets to version control.

Overview
ActIngest ingests a CSV file, generates vector embeddings using Azure OpenAI, and uploads documents to an Azure AI Search index that is configured for hybrid vector + semantic search. It is designed for Retrieval Augmented Generation (RAG) scenarios, including use as a data source in Azure AI Foundry or via your own Chat API calls.

Important: The ingestion now aggregates multiple CSV rows into a single Azure AI Search document to avoid the common “top N documents only” retrieval limitation in chat experiences. You can control the aggregation with RowsPerDocument.

What problem this solves
- Many chat UX and APIs fetch only a limited number of documents per turn (e.g., 20). If each CSV row is its own document, the LLM only “sees” a small slice of your dataset.
- By aggregating many rows per document, each retrieved document contains far more of the relevant dataset, allowing the LLM to answer questions with broader context.

Key features
- Automatic embedding dimension detection (adapts to your embedding model)
- Dynamic CSV schema handling (column name sanitization for Azure AI Search)
- Aggregation of rows into larger documents (configurable via RowsPerDocument)
- Batch processing with progress output
- Transient retry/backoff for embedding requests
- Create-or-update index schema (adds new fields automatically)

How it works (high level)
1) Read CSV headers and sanitize column names for indexing and filtering.
2) Aggregate multiple CSV rows into one “group document”:
   - content: a compact, concatenated text of the included rows for retrieval and embedding.
   - rows_json: a JSON array of the raw rows (not searchable), so the chat answer can cite and ground to exact source data.
   - Metadata: groupIndex, rowStart, rowEnd, documentRowCount.
3) Generate embeddings for document content and upload documents in batches.
4) Ensure index exists (create or update) with the required fields and vector/semantic configuration.

What the index contains
Core fields
- id (key): string
- content: searchable text used for both lexical/semantic and vector search
- contentVector: vector embedding of content (HNSW profile)
- source: absolute file path to the CSV used
- rowNumber: retained for backward compatibility; now set to the group’s starting row

New fields (aggregation)
- rows_json: string (JSON array of the raw rows included in the group document), retrievable only
- groupIndex: int (0-based group number for the dataset)
- rowStart: int (1-based CSV row number where this group begins)
- rowEnd: int (1-based CSV row number where this group ends)
- documentRowCount: int (number of CSV rows aggregated into this document)

Installation and prerequisites
- .NET 8 SDK
- Azure OpenAI resource with an embeddings deployment
- Azure AI Search service (admin key)
- A CSV file with a header row

Configuration
You can configure via appsettings.json (recommended for local dev) or environment variables.

Example appsettings.json
```json path=null start=null
{
  "AzureOpenAI": {
    "Endpoint": "https://your-openai-resource.cognitiveservices.azure.com",
    "ApiKey": "<REDACTED>",
    "ApiVersion": "2024-06-01",
    "EmbeddingsDeployment": "your-embeddings-deployment"
  },
  "AzureSearch": {
    "Endpoint": "https://your-search-service.search.windows.net",
    "AdminKey": "<REDACTED>",
    "IndexName": "autotheft-index"
  },
  "Ingest": {
    "CsvPath": "marc_exportcsv.csv",
    "BatchSize": 16,
    "MaxRows": 0,
    "MaxContentChars": 12000,
    "RowsPerDocument": 500
  }
}
```

Environment variables (alternative)
- AZURE_OPENAI_ENDPOINT
- AZURE_OPENAI_API_KEY
- AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT
- AZURE_OPENAI_API_VERSION
- AZURE_SEARCH_ENDPOINT
- AZURE_SEARCH_ADMIN_KEY
- AZURE_SEARCH_INDEX (or AZURE_SEARCH_INDEX_NAME in older docs)
- CSV_PATH (or INGEST_CSV_PATH in older docs)
- BATCH_SIZE (or INGEST_BATCH_SIZE)
- MAX_ROWS (or INGEST_MAX_ROWS)
- MAX_CONTENT_CHARS (or INGEST_MAX_CONTENT_CHARS)
- ROWS_PER_DOCUMENT

Command-line overrides
You can override key ingestion parameters via command-line flags. Command-line options take precedence over appsettings.json and environment variables.
- --batch-size, -b <int>
- --rows-per-document, -rpd <int>
- --max-rows, -m <int>
- --csv-path, -csv <path>
- -report

Usage synopsis
```sh path=null start=null
dotnet run -c Release -- [options]
```

Examples
```sh path=null start=null
# Override batch size, rows per document, and max rows
dotnet run -c Release -- -b 8 -rpd 750 -m 10000

# Specify a different CSV path
dotnet run -c Release -- -csv "C:/data/mydata.csv"

# Generate report against a specific CSV
dotnet run -c Release -- -report -csv "C:/data/mydata.csv"
```

Defaults (when options are not provided)
- BatchSize = 16
- RowsPerDocument = 500
- MaxRows = unlimited
- CsvPath = marc_exportcsv.csv

Notes
- The program prints the resolved configuration on startup (including RowsPerDocument).
- appsettings.local.json can be used to override local, sensitive values. Both appsettings.json and appsettings.local.json are optional and .gitignored.

Usage
Build
```sh path=null start=null
dotnet build -c Release
```

Ingest the CSV into Azure AI Search (default settings)
```sh path=null start=null
dotnet run --configuration Release
```
What happens:
- The app checks the CSV and Azure settings.
- Detects embedding dimensions automatically.
- Ensures the Azure AI Search index exists (create or update) with vector/semantic configuration and required fields.
- Reads the CSV, aggregates RowsPerDocument rows into a single group document, embeds the content, and uploads in batches of BatchSize documents per API call.

Controlling document size (RowsPerDocument)
- To aggregate 1000 rows per document:
```sh path=null start=null
$env:ROWS_PER_DOCUMENT=1000
dotnet run -c Release
```
Or with a command-line argument:
```sh path=null start=null
dotnet run -c Release -- --rows-per-document 1000
```
- To aggregate the entire CSV into a single document (small CSVs only):
```sh path=null start=null
$env:ROWS_PER_DOCUMENT=9999999
dotnet run -c Release
```
Or with a command-line argument:
```sh path=null start=null
dotnet run -c Release -- --rows-per-document 9999999
```
Caveat: Respect MaxContentChars and practical token limits. If content is too long, it will be truncated for embedding.

Controlling throughput
- BatchSize controls the number of documents sent per embedding/upload call (not rows per document).
- Example: upload 8 documents per call (each built from 500 rows) and process only the first 10,000 CSV rows:
```sh path=null start=null
$env:BATCH_SIZE=8
$env:MAX_ROWS=10000
dotnet run -c Release
```
Or with command-line arguments:
```sh path=null start=null
dotnet run -c Release -- -b 8 -m 10000
```

Selecting a different CSV
```sh path=null start=null
$env:CSV_PATH="C:/data/mydata.csv"
dotnet run -c Release
```
Or with a command-line argument:
```sh path=null start=null
dotnet run -c Release -- -csv "C:/data/mydata.csv"
```

What a group document looks like (conceptually)
```json path=null start=null
{
  "id": "marc_exportcsv-g12",
  "content": "Theft City: Denver; Year: 2023; ...\nTheft City: Aurora; Year: 2023; ...\n...",
  "rows_json": "[ { \"Theft City\": \"Denver\", ... }, { \"Theft City\": \"Aurora\", ... } ]",
  "source": "C:/Code/Engagements/ActIngest/marc_exportcsv.csv",
  "groupIndex": 12,
  "rowStart": 6001,
  "rowEnd": 6500,
  "documentRowCount": 500,
  "rowNumber": 6001,
  "contentVector": [ /* embedding floats */ ]
}
```

Querying from your own Chat API calls (increase topN)
If you control the API request that connects to Azure AI Search, increase the number of documents retrieved so the LLM can see multiple group documents when needed.
Example payload concept (exact shape varies by SDK):
```json path=null start=null
{
  "messages": [
    { "role": "system", "content": "You are a helpful assistant." },
    { "role": "user", "content": "What were the recovery rates by city in 2023?" }
  ],
  "enhancements": {
    "grounding": {
      "strategy": "azure_search",
      "parameters": {
        "endpoint": "https://<your-search>.search.windows.net",
        "indexName": "autotheft-index",
        "semanticConfiguration": "default",
        "queryType": "semantic",
        "inScope": true,
        "strictness": 3,
        "topNDocuments": 50
      }
    }
  }
}
```
Notes:
- Larger topNDocuments increases latency and cost. RowsPerDocument helps reduce the need to crank this number high.
- You can also add filters on original CSV fields (they’re indexed as filterable strings).

Using with Azure AI Foundry (UI)
- Foundry typically retrieves up to 20 documents. Because each document now contains many rows, it will still surface much more of your dataset per question.
- If you need even broader coverage, create a Prompt Flow that pages results and aggregates summaries (map-reduce RAG). This project’s aggregated documents are designed to make that strategy efficient.

Best practices for effective ingestion
- Choose sensible RowsPerDocument:
  - Small datasets: 1 document per dataset can work, but beware of token limits.
  - Medium datasets: 300–1000 rows per document is a good starting point.
  - Large datasets: partition by a meaningful key (e.g., year, state) and still aggregate; add filterable fields to narrow retrieval.
- Keep content compact:
  - content is what gets embedded. If rows are verbose, summarize or format the per-row text to include only the columns that drive relevance.
  - You can raise MaxContentChars, but excessively large content reduces embedding quality and increases latency.
- Use filters to improve precision:
  - The sanitized CSV columns are indexed as filterable strings. Use them to restrict search scope when you know the slice you need.

Troubleshooting
- Index already exists but schema didn’t update:
  - The app uses CreateOrUpdate; adding new fields is supported. If you previously created incompatible field definitions, manual cleanup (delete index) may be required.
- Document size too large:
  - Reduce RowsPerDocument or make per-row content more compact.
- Timeouts / throttling from embeddings API:
  - Lower BatchSize or add backoff by default (already included). Ensure your Azure OpenAI quota is sufficient.

Security and secrets
- Never hardcode secrets. Use appsettings.local.json and/or environment variables.
- Do not print or log secrets. The program prints only non-sensitive configuration values.

Development notes
- Language/runtime: C# / .NET 8
- Azure SDKs: Azure.Search.Documents
- CSV parsing: CsvHelper
- Vector search: HNSW profile with semantic configuration named "default"

Example end-to-end session (PowerShell)
```sh path=null start=null
# Set required env vars (replace placeholders)
$env:AZURE_OPENAI_ENDPOINT = "https://<your-openai>.cognitiveservices.azure.com"
$env:AZURE_OPENAI_API_KEY = "{{AZURE_OPENAI_API_KEY}}"
$env:AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT = "<embeddings-deployment>"
$env:AZURE_SEARCH_ENDPOINT = "https://<your-search>.search.windows.net"
$env:AZURE_SEARCH_ADMIN_KEY = "{{AZURE_SEARCH_ADMIN_KEY}}"
$env:AZURE_SEARCH_INDEX = "autotheft-index"
$env:CSV_PATH = "C:/data/marc_exportcsv.csv"
$env:ROWS_PER_DOCUMENT = 750
$env:BATCH_SIZE = 12

# Build & run
dotnet build -c Release
dotnet run -c Release
```

Report generator (optional)
The application also includes a simple report generator for theft/recovery stats. To run it:
```sh path=null start=null
dotnet run -- -report
```
You can combine -report with other options, for example to specify a CSV path:
```sh path=null start=null
dotnet run -c Release -- -report -csv "C:/data/mydata.csv"
```
It reads the configured CSV and writes TheftRecoveryReport.md in the current working directory with a summary table and samples.

License
MIT (or specify your preferred license)

## Data Ingestion Flow (Mermaid Diagram)

```mermaid
flowchart TD
    A(App Startup & Load Config) --> B[Read & Sanitize CSV Headers]
    B --> C[Aggregate Rows Into Group Document]
    C --> D[Generate Embeddings via Azure OpenAI]
    D --> E{Semantic & Index Setup}
    E --> E1[Create/Update Semantic Configuration]
    E --> E2[Create/Update Search Index]
    E2 --> F[Upload Documents to Azure AI Search]
    F --> G{Optionally: Run Search Queries}
```
