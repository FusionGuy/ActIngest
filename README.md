# ActIngest: CSV to Azure AI Search Vector Index (.NET 8 / C#)

> **Security Notice**  
> The `appsettings.json` file is required for local development and contains sensitive keys and endpoints. This file is now ignored by git (see `.gitignore`) to help prevent accidental exposure. Do not commit actual secrets to version control.

## Overview

This console application ingests a CSV file containing auto theft data, generates embeddings using Azure OpenAI, and creates/uploads documents to an Azure AI Search index with vector search capabilities.

## Features

- **Automatic embedding dimension detection** - adapts to different embedding models
- **Dynamic CSV schema handling** - reads/sanitizes headers for Azure AI Search
- **Batch processing** - efficiently processes large files in configurable batches
- **Retry logic** - handles transient API errors with exponential backoff
- **Progress reporting** - shows upload progress and status
- **Flexible configuration** - supports both `appsettings.json` (local dev) and environment variables

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
- Azure OpenAI resource with an embeddings deployment (e.g., `text-embedding-ada-002`)
- Azure AI Search service (admin access required)
- CSV file with headers in the first row

## Configuration

### appsettings.json (Recommended for local development)

**Required:**  
Create an `appsettings.json` file in the project root.  
Example (do **not** commit real secrets):

```json
{
  "AzureOpenAI": {
    "Endpoint": "https://your-openai-resource.cognitiveservices.azure.com",
    "ApiKey": "your-api-key-here",
    "ApiVersion": "2023-05-15",
    "EmbeddingsDeployment": "text-embedding-ada-002"
  },
  "AzureSearch": {
    "Endpoint": "https://your-search-service.search.windows.net",
    "AdminKey": "your-admin-key-here",
    "IndexName": "autotheft-index"
  },
  "Ingest": {
    "CsvPath": "marc_exportcsv.csv",
    "BatchSize": 16,
    "MaxRows": 0,
    "MaxContentChars": 12000
  }
}
```

Your `appsettings.json` must contain valid values for your Azure resources.  
**This file is .gitignored and must be shared securely between collaborators.**

For additional security, create an `appsettings.local.json` file (also .gitignored) to override sensitive values for your own environment.

### Environment Variables (Alternative)

You may instead set the following environment variables:

- `AZURE_OPENAI_ENDPOINT`
- `AZURE_OPENAI_API_KEY`
- `AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT`
- `AZURE_OPENAI_API_VERSION`
- `AZURE_SEARCH_ENDPOINT`
- `AZURE_SEARCH_ADMIN_KEY`
- `AZURE_SEARCH_INDEX_NAME`
- `INGEST_CSV_PATH`
- `INGEST_BATCH_SIZE`
- `INGEST_MAX_ROWS`
- `INGEST_MAX_CONTENT_CHARS`

## Running the Application

**Basic usage:**  (ingest CSV into Azure AI Search)

```sh
dotnet run --configuration Release
```

Configuration is loaded from either `appsettings.json` or the environment, as described above.

## Generating the Report

To generate the theft recovery report:

```sh
dotnet run -- -report
```

This will run the report generator, using the configured CSV input, and output the results to the console or a file as implemented.

## Notes

- Ensure all required Azure resources are set up before running.
- Do not commit `appsettings.json`—this file is included in `.gitignore`.
- For collaboration, share configuration files securely.
- For development, test with sample CSV data before using real data/keys.

## License

[MIT](LICENSE) (or specify your preferred license here)
