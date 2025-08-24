# ActIngest: CSV to Azure AI Search Vector Index (C# / .NET 8)

This console app reads a CSV file, generates embeddings using Azure OpenAI, and creates/uploads an Azure AI Search index with a vector field for hybrid/vector search.

It assumes the CSV's first line contains column titles (headers). Each row becomes a document with:
- id: "<fileName>:<rowNumber>"
- content: concatenation of "Header: Value" lines for all non-empty fields
- contentVector: embedding for `content`
- original columns as additional string fields (sanitized)

## Prerequisites
- .NET 8 SDK
- Azure OpenAI deployment (embeddings)
- Azure AI Search service (admin key)

## Environment variables
Export these before running:

- AZURE_OPENAI_ENDPOINT: your Azure OpenAI endpoint, e.g. https://my-openai-resource.openai.azure.com/
- AZURE_OPENAI_API_KEY: admin key for the Azure OpenAI resource
- AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT: embedding deployment name (e.g., text-embedding-3-large or your custom deployment name)
- AZURE_SEARCH_ENDPOINT: your Azure AI Search endpoint, e.g. https://my-search.search.windows.net
- AZURE_SEARCH_ADMIN_KEY: admin key for the Search service
- AZURE_SEARCH_INDEX: index name to create/use (default: autotheft-index)
- CSV_PATH: path to csv (default: marc_exportcsv.csv)
- BATCH_SIZE: batch size for embedding/indexing (default: 16)
- MAX_ROWS: optional limit on number of rows to ingest
- MAX_CONTENT_CHARS: optional max characters to send to embedding API per row (default: 12000)

Example (zsh):

```bash
export AZURE_OPENAI_ENDPOINT="https://<your-openai>.openai.azure.com"
export AZURE_OPENAI_API_KEY="{{AZURE_OPENAI_API_KEY}}"
export AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT="text-embedding-3-large"
export AZURE_SEARCH_ENDPOINT="https://<your-search>.search.windows.net"
export AZURE_SEARCH_ADMIN_KEY="{{AZURE_SEARCH_ADMIN_KEY}}"
export AZURE_SEARCH_INDEX="autotheft-index"
export CSV_PATH="marc_exportcsv.csv"
export BATCH_SIZE=16
```

Note: Replace {{AZURE_OPENAI_API_KEY}} and {{AZURE_SEARCH_ADMIN_KEY}} with local environment variables or secret manager references; avoid pasting actual keys in shell history.

## Build and run

```bash
# restore and build
dotnet build -c Release

# run
dotnet run -c Release
```

The app will:
1. Detect the embedding vector dimensions automatically by calling the embedding deployment.
2. Create the Azure AI Search index if it does not exist (HNSW vector search profile included).
3. Stream your CSV, batch embedding requests, then upload documents in batches.

## Notes
- Field names are sanitized to meet Azure AI Search requirements; original column values are stored under these sanitized names and are filterable.
- If you need to recreate the index with a different schema, delete it in the Azure portal or with CLI/SDK, then re-run.
- For very large CSVs, consider reducing BATCH_SIZE or setting MAX_ROWS for a trial run first.
- Distance metric defaults for HNSW; adjust algorithm settings in Program.cs if you need custom parameters.
