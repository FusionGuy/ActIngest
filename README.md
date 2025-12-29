# ActIngest

**Universal JSON → Azure AI Search Vector Index Ingestion Tool**

ActIngest is a .NET 8 C# application that ingests **any JSON dataset**, automatically detects the schema, generates vector embeddings using Azure OpenAI, and uploads documents to Azure AI Search for Retrieval Augmented Generation (RAG) scenarios.

## Key Features

- **Dynamic schema detection** — Works with any JSON array dataset without configuration. Fields are automatically discovered and indexed.
- **Row aggregation** — Combines multiple JSON records into single search documents to overcome the "top N documents only" retrieval limitation in chat experiences.
- **Automatic embedding dimensions** — Probes your Azure OpenAI model to detect vector dimensions automatically.
- **Auto-generated statistics** — Creates summary documents with field value distributions for better LLM understanding.
- **Batch processing** — Efficient batch uploads with retry logic and exponential backoff.
- **Flexible configuration** — Configure via JSON files, environment variables, or command-line arguments.

---

## Table of Contents

- [How It Works](#how-it-works)
- [Installation](#installation)
- [Configuration](#configuration)
- [Usage Examples](#usage-examples)
- [Use Cases](#use-cases)
- [Index Schema](#index-schema)
- [Best Practices](#best-practices)
- [Troubleshooting](#troubleshooting)

---

## How It Works

### Processing Pipeline

```mermaid
flowchart TD
    A[Load Configuration] --> B[Detect Embedding Dimensions]
    B --> C[Read JSON & Discover Fields]
    C --> D[Aggregate Rows into Documents]
    D --> E[Generate Embeddings]
    E --> F[Upload to Azure AI Search]
    F --> G[Create Summary Statistics]
    G --> H[Upload Summary Document]
```

### Document Aggregation

ActIngest solves a common RAG limitation: most chat APIs retrieve only 10-20 documents per query. If each JSON record is its own document, the LLM sees only a tiny slice of your data.

**Solution:** Multiple JSON records are combined into single search documents:

```
JSON Records 1-500    →  Document 0  (content + rows_json)
JSON Records 501-1000 →  Document 1  (content + rows_json)
JSON Records 1001-1500 → Document 2  (content + rows_json)
...
```

Each document contains:
- `content`: Searchable text in `FieldName: Value; FieldName: Value;` format
- `rows_json`: Original JSON array for grounding LLM responses to source data
- Metadata: `groupIndex`, `rowStart`, `rowEnd`, `documentRowCount`

### Schema-Agnostic Content Generation

For every JSON record, ActIngest generates searchable content by iterating all properties:

```
Name: John Smith; Email: john@example.com; Department: Engineering; Hire Date: 2023-01-15;
```

This format works for **any dataset** — product catalogs, employee records, sensor data, financial transactions, etc.

### Automatic Statistics

ActIngest creates a summary document with field statistics:

```
Data Statistics Summary

Total records in dataset: 50,000
Total fields detected: 12

Department (Top values):
  - Engineering: 15,000 (30.0%)
  - Sales: 12,500 (25.0%)
  - Marketing: 8,000 (16.0%)
  ...

Status (Top values):
  - Active: 45,000 (90.0%)
  - Inactive: 5,000 (10.0%)

EmployeeID: 50,000 unique values (high cardinality - likely identifier or free-text)
```

This helps LLMs answer aggregate questions like "What's the most common department?" without scanning all documents.

---

## Installation

### Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Azure OpenAI resource with an embeddings deployment (e.g., `text-embedding-ada-002`, `text-embedding-3-small`)
- Azure AI Search service with admin key
- A JSON file containing an array of objects

### Build

```bash
# Clone the repository
git clone <repository-url>
cd ActIngest

# Build (Release recommended for performance)
dotnet build -c Release
```

---

## Configuration

ActIngest loads configuration from multiple sources (in order of precedence):

1. **Command-line arguments** (highest priority)
2. **Environment variables**
3. **`appsettings.local.json`** (optional, gitignored)
4. **`appsettings.json`** (optional, gitignored)

### Required Settings

| Setting | Environment Variable | JSON Path | Description |
|---------|---------------------|-----------|-------------|
| Azure OpenAI Endpoint | `AZURE_OPENAI_ENDPOINT` | `AzureOpenAI:Endpoint` | Your Azure OpenAI resource URL |
| Azure OpenAI API Key | `AZURE_OPENAI_API_KEY` | `AzureOpenAI:ApiKey` | API key for authentication |
| Embeddings Deployment | `AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT` | `AzureOpenAI:EmbeddingsDeployment` | Name of your embeddings model deployment |
| Azure Search Endpoint | `AZURE_SEARCH_ENDPOINT` | `AzureSearch:Endpoint` | Your Azure AI Search service URL |
| Azure Search Admin Key | `AZURE_SEARCH_ADMIN_KEY` | `AzureSearch:AdminKey` | Admin key for index management |

### Optional Settings

| Setting | Environment Variable | JSON Path | Default | Description |
|---------|---------------------|-----------|---------|-------------|
| Index Name | `AZURE_SEARCH_INDEX` | `AzureSearch:IndexName` | `autotheft-index` | Target search index name |
| JSON Path | `JSON_PATH` | `Ingest:JsonPath` | `marc_export.json` | Path to input JSON file |
| Batch Size | `BATCH_SIZE` | `Ingest:BatchSize` | `16` | Documents per embedding API call |
| Rows Per Document | `ROWS_PER_DOCUMENT` | `Ingest:RowsPerDocument` | `500` | JSON records aggregated per document |
| Max Rows | `MAX_ROWS` | `Ingest:MaxRows` | unlimited | Limit records to process |
| Max Content Chars | `MAX_CONTENT_CHARS` | `Ingest:MaxContentChars` | `12000` | Truncate content before embedding |

### Example `appsettings.json`

```json
{
  "AzureOpenAI": {
    "Endpoint": "https://your-openai.cognitiveservices.azure.com",
    "ApiKey": "your-api-key",
    "EmbeddingsDeployment": "text-embedding-ada-002"
  },
  "AzureSearch": {
    "Endpoint": "https://your-search.search.windows.net",
    "AdminKey": "your-admin-key",
    "IndexName": "my-index"
  },
  "Ingest": {
    "JsonPath": "data.json",
    "BatchSize": 16,
    "RowsPerDocument": 500
  }
}
```

> ⚠️ **Security:** Never commit `appsettings.json` with real credentials. Both `appsettings.json` and `appsettings.local.json` are gitignored.

### Command-Line Arguments

| Argument | Short | Description |
|----------|-------|-------------|
| `--json-path <path>` | `-json` | Path to JSON input file |
| `--batch-size <n>` | `-b` | Documents per API call |
| `--rows-per-document <n>` | `-rpd` | Records per document |
| `--max-rows <n>` | `-m` | Maximum records to process |

---

## Usage Examples

### Basic Ingestion

```bash
# Run with default settings (uses appsettings.json)
dotnet run -c Release

# Specify a different JSON file
dotnet run -c Release -- --json-path "products.json"

# Short form
dotnet run -c Release -- -json "products.json"
```

### Controlling Aggregation

```bash
# Aggregate 1000 records per document (fewer, larger documents)
dotnet run -c Release -- --rows-per-document 1000

# Aggregate 100 records per document (more, smaller documents)
dotnet run -c Release -- -rpd 100

# Process entire dataset as one document (small datasets only)
dotnet run -c Release -- -rpd 999999
```

### Limiting Data

```bash
# Process only first 10,000 records (for testing)
dotnet run -c Release -- --max-rows 10000

# Combine with other options
dotnet run -c Release -- -json "large-dataset.json" -m 5000 -rpd 250
```

### Controlling Throughput

```bash
# Smaller batches (if hitting rate limits)
dotnet run -c Release -- --batch-size 4

# Larger batches (faster, if quota allows)
dotnet run -c Release -- -b 32
```

### Using Environment Variables (Bash)

```bash
export AZURE_OPENAI_ENDPOINT="https://my-openai.cognitiveservices.azure.com"
export AZURE_OPENAI_API_KEY="sk-..."
export AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT="text-embedding-3-small"
export AZURE_SEARCH_ENDPOINT="https://my-search.search.windows.net"
export AZURE_SEARCH_ADMIN_KEY="..."
export AZURE_SEARCH_INDEX="products-index"
export JSON_PATH="products.json"
export ROWS_PER_DOCUMENT="750"

dotnet run -c Release
```

### Using Environment Variables (PowerShell)

```powershell
$env:AZURE_OPENAI_ENDPOINT = "https://my-openai.cognitiveservices.azure.com"
$env:AZURE_OPENAI_API_KEY = "sk-..."
$env:AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT = "text-embedding-3-small"
$env:AZURE_SEARCH_ENDPOINT = "https://my-search.search.windows.net"
$env:AZURE_SEARCH_ADMIN_KEY = "..."
$env:AZURE_SEARCH_INDEX = "products-index"
$env:JSON_PATH = "products.json"
$env:ROWS_PER_DOCUMENT = "750"

dotnet run -c Release
```

---

## Use Cases

### 1. Product Catalog Search

**Input:** `products.json`
```json
[
  {"SKU": "ABC123", "Name": "Wireless Mouse", "Category": "Electronics", "Price": 29.99, "Brand": "TechCo"},
  {"SKU": "DEF456", "Name": "USB-C Cable", "Category": "Electronics", "Price": 12.99, "Brand": "CablePro"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "products.json" -rpd 200
```

**Result:** Each search document contains ~200 products. Users can ask:
- "What wireless mice do you have under $50?"
- "Show me all TechCo products"
- "What's the most common product category?"

---

### 2. Employee Directory

**Input:** `employees.json`
```json
[
  {"EmployeeID": "E001", "Name": "Alice Johnson", "Department": "Engineering", "Location": "Seattle", "StartDate": "2020-03-15"},
  {"EmployeeID": "E002", "Name": "Bob Smith", "Department": "Sales", "Location": "New York", "StartDate": "2019-07-22"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "employees.json" -rpd 500
```

**Result:** HR chatbot can answer:
- "Who works in the Seattle office?"
- "List all Engineering team members"
- "Which department has the most employees?"

---

### 3. Financial Transactions

**Input:** `transactions.json`
```json
[
  {"TransactionID": "T001", "Date": "2024-01-15", "Amount": 150.00, "Category": "Office Supplies", "Vendor": "Staples"},
  {"TransactionID": "T002", "Date": "2024-01-16", "Amount": 2500.00, "Category": "Software", "Vendor": "Microsoft"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "transactions.json" -rpd 1000
```

**Result:** Finance assistant can answer:
- "What did we spend on software last month?"
- "Show transactions over $1000"
- "Who are our top vendors by spend?"

---

### 4. IoT Sensor Data

**Input:** `sensor_readings.json`
```json
[
  {"SensorID": "S001", "Timestamp": "2024-01-15T10:30:00Z", "Temperature": 72.5, "Humidity": 45, "Location": "Building A"},
  {"SensorID": "S002", "Timestamp": "2024-01-15T10:30:00Z", "Temperature": 68.2, "Humidity": 52, "Location": "Building B"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "sensor_readings.json" -rpd 2000
```

**Result:** Monitoring chatbot can answer:
- "What's the average temperature in Building A?"
- "Show me humidity readings above 60%"
- "Which sensors recorded the highest temperatures?"

---

### 5. Customer Support Tickets

**Input:** `tickets.json`
```json
[
  {"TicketID": "TKT-001", "Customer": "Acme Corp", "Subject": "Login issues", "Priority": "High", "Status": "Open", "CreatedDate": "2024-01-10"},
  {"TicketID": "TKT-002", "Customer": "GlobalTech", "Subject": "Billing question", "Priority": "Low", "Status": "Resolved", "CreatedDate": "2024-01-11"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "tickets.json" -rpd 300
```

**Result:** Support dashboard can answer:
- "How many high-priority tickets are open?"
- "What are the most common support issues?"
- "Show me all tickets from Acme Corp"

---

### 6. Research Paper Metadata

**Input:** `papers.json`
```json
[
  {"DOI": "10.1234/example", "Title": "Machine Learning in Healthcare", "Authors": "Smith, J.; Jones, A.", "Year": 2023, "Journal": "Nature Medicine", "Citations": 150},
  {"DOI": "10.5678/sample", "Title": "Deep Learning for NLP", "Authors": "Brown, B.", "Year": 2022, "Journal": "ACL", "Citations": 320}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "papers.json" -rpd 100
```

**Result:** Research assistant can answer:
- "Find papers about machine learning in healthcare"
- "What are the most cited papers from 2023?"
- "Show me papers by Smith, J."

---

### 7. Real Estate Listings

**Input:** `listings.json`
```json
[
  {"MLS": "12345", "Address": "123 Main St", "City": "Denver", "Price": 450000, "Bedrooms": 3, "SqFt": 1800, "Type": "Single Family"},
  {"MLS": "67890", "Address": "456 Oak Ave", "City": "Boulder", "Price": 625000, "Bedrooms": 4, "SqFt": 2400, "Type": "Single Family"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "listings.json" -rpd 150
```

**Result:** Real estate chatbot can answer:
- "Show me 3-bedroom homes in Denver under $500K"
- "What's the average price per square foot in Boulder?"
- "Find listings with more than 2000 sqft"

---

### 8. Inventory Management

**Input:** `inventory.json`
```json
[
  {"PartNumber": "PN-001", "Description": "Ball Bearing 10mm", "Warehouse": "West", "Quantity": 5000, "ReorderLevel": 1000, "Supplier": "BearingCo"},
  {"PartNumber": "PN-002", "Description": "Steel Rod 1m", "Warehouse": "East", "Quantity": 200, "ReorderLevel": 500, "Supplier": "MetalWorks"}
]
```

**Command:**
```bash
dotnet run -c Release -- -json "inventory.json" -rpd 500
```

**Result:** Inventory assistant can answer:
- "What items are below reorder level?"
- "Show me all parts from BearingCo"
- "What's in the West warehouse?"

---

## Index Schema

ActIngest creates an Azure AI Search index with the following fields:

| Field | Type | Searchable | Filterable | Description |
|-------|------|------------|------------|-------------|
| `id` | String (Key) | No | Yes | Unique document identifier |
| `content` | String | Yes | No | Aggregated searchable text |
| `contentVector` | Vector | N/A | N/A | Embedding for similarity search |
| `source` | String | No | Yes | Source file path |
| `rows_json` | String | No | No | Original JSON records (for grounding) |
| `groupIndex` | Int32 | No | Yes | 0-based document index |
| `rowStart` | Int32 | No | Yes | First record number in document |
| `rowEnd` | Int32 | No | Yes | Last record number in document |
| `documentRowCount` | Int32 | No | Yes | Records in this document |
| `rowNumber` | Int32 | No | Yes | Legacy field (equals rowStart) |

### Vector Search Configuration

- **Algorithm:** HNSW (Hierarchical Navigable Small World)
- **Profile:** `myHnswProfile`
- **Semantic Configuration:** `default` (uses `content` field)

### Example Document

```json
{
  "id": "products-g5",
  "content": "SKU: ABC123; Name: Wireless Mouse; Category: Electronics; Price: 29.99; Brand: TechCo; SKU: DEF456; Name: USB-C Cable; ...",
  "contentVector": [0.0123, -0.0456, ...],
  "source": "/data/products.json",
  "rows_json": "[{\"SKU\":\"ABC123\",\"Name\":\"Wireless Mouse\",...},{\"SKU\":\"DEF456\",...}]",
  "groupIndex": 5,
  "rowStart": 1001,
  "rowEnd": 1200,
  "documentRowCount": 200,
  "rowNumber": 1001
}
```

---

## Best Practices

### Choosing `RowsPerDocument`

| Dataset Size | Recommended Setting | Rationale |
|--------------|--------------------|-----------| 
| < 1,000 records | 100-500 | Balance between document count and content size |
| 1,000 - 10,000 | 500-1,000 | Good coverage per retrieved document |
| 10,000 - 100,000 | 1,000-2,000 | Minimize document count while staying under token limits |
| > 100,000 | 1,000-2,000 + filters | Use filters to narrow scope before retrieval |

### Optimizing for RAG

1. **Increase `topNDocuments`** in your search queries to retrieve more aggregated documents
2. **Use filters** to narrow results before vector search
3. **Include `rows_json`** in responses so the LLM can cite specific records

### Handling Large Datasets

```bash
# Process incrementally with --max-rows
dotnet run -c Release -- -m 50000   # First 50K records
# (Delete index or use different index name for next batch)
```

### Rate Limiting

If you encounter Azure OpenAI rate limits:
1. Reduce `--batch-size` (e.g., `-b 4`)
2. The app automatically retries with exponential backoff
3. Consider using a higher-tier Azure OpenAI deployment

---

## Troubleshooting

### "JSON_PATH does not exist"

The specified JSON file wasn't found. Check:
- The path is correct (relative to working directory or absolute)
- The file exists and is readable

### "Missing required configuration"

A required Azure setting is missing. Ensure all required settings are configured via:
- `appsettings.json` or `appsettings.local.json`
- Environment variables
- The error message indicates which setting is missing

### "Embeddings request failed: 429"

You're hitting Azure OpenAI rate limits. Try:
- Reducing `--batch-size`
- Waiting and retrying (automatic)
- Upgrading your Azure OpenAI tier

### Index schema conflicts

If you modified field types incompatibly:
1. Delete the existing index in Azure Portal
2. Re-run ingestion to create a fresh index

### Content truncation warnings

If content exceeds `MaxContentChars`, it's truncated before embedding. Consider:
- Reducing `RowsPerDocument`
- Increasing `MaxContentChars` (but watch token limits)

---

## Security Notes

- **Never commit secrets** — `appsettings.json` and `appsettings.local.json` are gitignored
- **Use environment variables** in production/CI environments
- **Configuration output masks sensitive values** — API keys are partially hidden in console output

---

## License

MIT License — See [LICENSE](LICENSE) for details.
