// ============================================================================
// Copyright 2025 Planet Technologies, Inc.
// Author: Marc Merritt (mmerritt@goplanet.com)
// File: Program.cs
// Description: Ingestion utility for Azure AI Search with OpenAI embeddings.
// License: All rights reserved.
// ============================================================================

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;

namespace ActIngest;

/// <summary>
/// Main program class for ingesting JSON data into Azure AI Search using OpenAI embeddings.
/// </summary>
internal class Program
{
    /// <summary>
    /// Entry point for the ingestion utility. Reads JSON, detects dimensions, ensures index,
    /// and streams batch ingestion w/ embedding calls.
    /// Returns exit code.
    /// </summary>
    /// <param name="args">Command-line arguments</param>
    /// <returns>Exit code: 0 for success, 1 for error</returns>
    private static async Task<int> RunIngestionAsync(string[] args)
    {
        try
        {
        // Parse command-line overrides first so they can supersede env/appsettings defaults.
        ParseCommandLine(args, out int? cliBatchSize, out int? cliRowsPerDoc, out int? cliMaxRows, out string? cliJsonPath);

            // Load configuration from environment variables and optional JSON.
            var settings = AppSettings.FromEnvironment();

        // Apply command-line overrides (if provided)
        settings.ApplyOverrides(cliJsonPath, cliBatchSize, cliRowsPerDoc, cliMaxRows);

            // Pipeline Overview:
            // 1. Parse CLI args to override configuration.
            // 2. Load AppSettings from environment and appsettings.json.
            // 3. Validate the existence of the source JSON file after overrides.
            // 4. Initialize Azure Search clients (index and document operations).
            // 5. Detect embedding vector dimensions by probing the embedding model.
            // 6. Read JSON dataset and extract headers (schema-agnostic approach).
            // 7. Ensure the Azure AI Search index exists (create or update schema).
            // 8. Stream records, aggregate rows into documents to reduce API calls.
            // 9. Batch embedding requests, attach vectors, and upload documents.
            // 10. Generate dataset-level summary documents and ingest them.
            // Notes: Grouping and batching improve throughput and relevance.

        // Validate existence of required JSON source file after overrides are applied.
        if (!File.Exists(settings.JsonPath))
        {
            throw new FileNotFoundException($"JSON_PATH '{settings.JsonPath}' does not exist.");
        }

            settings.PrintSummary();

            // Initialize clients
            using var http = new HttpClient();
            var indexClient = new SearchIndexClient(new Uri(settings.AzureSearchEndpoint), new AzureKeyCredential(settings.AzureSearchAdminKey));
            var searchClient = new SearchClient(new Uri(settings.AzureSearchEndpoint), settings.IndexName, new AzureKeyCredential(settings.AzureSearchAdminKey));

            // Detect embedding dimensions
            // Probe the embedding model to determine vector dimensionality.
            Console.WriteLine("Detecting embedding dimensions...");
            int embeddingDimensions = await DetectEmbeddingDimensionsAsync(http, settings);
            Console.WriteLine($"Embedding dimensions: {embeddingDimensions}");

            // Read JSON and get field names
            Console.WriteLine($"Reading JSON data from {settings.JsonPath} ...");
            var jsonData = await ReadJsonDataAsync(settings.JsonPath);
            var (originalHeaders, sanitizedMap) = GetJsonHeaders(jsonData);
            Console.WriteLine($"Found {originalHeaders.Count} columns in JSON data.");

            // Ensure / create the Azure AI Search index
            // Create the Azure AI Search index if it does not exist.
            // Pass empty list since we don't want individual column fields in the index
            await EnsureIndexAsync(indexClient, settings.IndexName, new List<string>(), embeddingDimensions);

            // Ingest rows in batches: read CSV streaming, aggregate rows into group documents, embed, and upload
            // Parameters for batching ingest.
            int batchSize = settings.BatchSize;
            int maxRows = settings.MaxRows ?? int.MaxValue;
            int rowsPerDoc = settings.RowsPerDocument;
            Console.WriteLine($"Starting ingestion in batches of {batchSize} documents; aggregating {rowsPerDoc} rows per document{(settings.MaxRows.HasValue ? $", max rows: {settings.MaxRows}" : string.Empty)}...");

            var embeddingInputs = new List<string>(batchSize);
            var pendingDocs = new List<SearchDocument>(batchSize);
            int rowNumber = 0;
            int totalUploaded = 0;

            // Grouping state
            var currentGroupLines = new List<string>(rowsPerDoc);
            var currentGroupRows = new List<Dictionary<string, string?>>(rowsPerDoc);
            int currentGroupStartRow = 0;
            int currentGroupIndex = 0;

            // Finalize current group by constructing a SearchDocument and queueing it
            // for embedding and upload. This aggregates up to RowsPerDocument rows into
            // a single semantic chunk, which improves vector search performance and
            // reduces the number of embedding API calls.
            void FinalizeGroupAndQueue()
            {
                if (currentGroupLines.Count == 0)
                    return;

                string fileName = Path.GetFileNameWithoutExtension(settings.JsonPath);
                string id = $"{fileName}-g{currentGroupIndex}";

                string content = string.Join('\n', currentGroupLines).Trim();
                var doc = new SearchDocument
                {
                    ["id"] = id,
                    ["content"] = content,
                    ["source"] = Path.GetFullPath(settings.JsonPath),
                    ["groupIndex"] = currentGroupIndex,
                    ["rowStart"] = currentGroupStartRow,
                    ["rowEnd"] = rowNumber,
                    ["documentRowCount"] = currentGroupLines.Count,
                    ["rowNumber"] = currentGroupStartRow, // legacy compatibility
                    ["rows_json"] = System.Text.Json.JsonSerializer.Serialize(currentGroupRows)
                };

                embeddingInputs.Add(TruncateForEmbedding(content, settings.MaxContentChars));
                pendingDocs.Add(doc);

                // Reset group
                currentGroupLines.Clear();
                currentGroupRows.Clear();
                currentGroupStartRow = 0;
                currentGroupIndex++;
            }

            // Main JSON ingestion loop: process records, batch for embedding/upload
            foreach (var record in jsonData.EnumerateArray())
            {
                if (rowNumber >= maxRows) break;
                rowNumber++;

                if (currentGroupLines.Count == 0)
                {
                    currentGroupStartRow = rowNumber;
                }

                // Build searchable text from all fields in this row (schema-agnostic)
                var rowContent = new StringBuilder();
                var rowDict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                
                // Extract all properties generically
                foreach (var property in record.EnumerateObject())
                {
                    string? value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
                    rowDict[property.Name] = value;
                    
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        rowContent.Append(property.Name).Append(": ").Append(value).Append("; ");
                    }
                }
                
                string rowText = rowContent.ToString().TrimEnd();
                if (!string.IsNullOrEmpty(rowText))
                {
                    currentGroupLines.Add(rowText);
                    currentGroupRows.Add(rowDict);
                }

                // If we reached the configured rows-per-document, finalize this group
                if (currentGroupLines.Count >= rowsPerDoc)
                {
                    FinalizeGroupAndQueue();
                }

                // If we have enough documents queued for an upload, flush
                if (embeddingInputs.Count >= batchSize)
                {
                    totalUploaded += await EmbedAndUploadBatchAsync(http, searchClient, settings, embeddingInputs, pendingDocs);
                    embeddingInputs.Clear();
                    pendingDocs.Clear();
                    Console.WriteLine($"Uploaded so far: {totalUploaded} documents.");
                }
            }

            // Finalize any partial group and flush remaining batch
            if (currentGroupLines.Count > 0)
            {
                FinalizeGroupAndQueue();
            }
            if (embeddingInputs.Count > 0)
            {
                int uploaded = await EmbedAndUploadBatchAsync(http, searchClient, settings, embeddingInputs, pendingDocs);
                totalUploaded += uploaded;
            }

            // Create and upload summary documents for better LLM understanding
            Console.WriteLine("Creating summary documents...");
            var summaryDocs = await CreateSummaryDocumentsAsync(jsonData, settings);
            if (summaryDocs.Count > 0)
            {
                // Upload summary documents in batches
                var summaryBatches = new List<(List<string> inputs, List<SearchDocument> docs)>();
                var currentSummaryInputs = new List<string>();
                var currentSummaryDocs = new List<SearchDocument>();
                
                foreach (var doc in summaryDocs)
                {
                    currentSummaryInputs.Add(TruncateForEmbedding(doc["content"]?.ToString() ?? string.Empty, settings.MaxContentChars));
                    currentSummaryDocs.Add(doc);
                    
                    if (currentSummaryInputs.Count >= batchSize)
                    {
                        summaryBatches.Add((new List<string>(currentSummaryInputs), new List<SearchDocument>(currentSummaryDocs)));
                        currentSummaryInputs.Clear();
                        currentSummaryDocs.Clear();
                    }
                }
                
                // Add any remaining documents
                if (currentSummaryInputs.Count > 0)
                {
                    summaryBatches.Add((currentSummaryInputs, currentSummaryDocs));
                }
                
                // Upload all batches
                int totalSummaryUploaded = 0;
                foreach (var (inputs, docs) in summaryBatches)
                {
                    await EmbedAndUploadBatchAsync(http, searchClient, settings, inputs, docs);
                    totalSummaryUploaded += docs.Count;
                }
                
                Console.WriteLine($"Summary documents uploaded: {totalSummaryUploaded}");
                totalUploaded += totalSummaryUploaded;
            }
            
            Console.WriteLine($"Ingestion complete. Total documents uploaded: {totalUploaded}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    /// <summary>
    /// Parses supported command-line options, leaving all other args untouched.
    /// Supported options:
    ///   --batch-size | -b <int>
    ///   --rows-per-document | -rpd <int>
    ///   --max-rows | -m <int>
    ///   --json-path | -json <path>
    /// </summary>
    private static void ParseCommandLine(string[] args, out int? batchSize, out int? rowsPerDoc, out int? maxRows, out string? jsonPath)
    {
        batchSize = null;
        rowsPerDoc = null;
        maxRows = null;
        jsonPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.Equals("--batch-size", StringComparison.OrdinalIgnoreCase) || a.Equals("-b", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--batch-size requires a value");
                if (!int.TryParse(args[++i], out var v) || v <= 0) throw new ArgumentException("--batch-size must be a positive integer");
                batchSize = v;
            }
            else if (a.Equals("--rows-per-document", StringComparison.OrdinalIgnoreCase) || a.Equals("-rpd", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--rows-per-document requires a value");
                if (!int.TryParse(args[++i], out var v) || v <= 0) throw new ArgumentException("--rows-per-document must be a positive integer");
                rowsPerDoc = v;
            }
            else if (a.Equals("--max-rows", StringComparison.OrdinalIgnoreCase) || a.Equals("-m", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--max-rows requires a value");
                if (!int.TryParse(args[++i], out var v)) throw new ArgumentException("--max-rows must be an integer");
                maxRows = v;
            }
            else if (a.Equals("--json-path", StringComparison.OrdinalIgnoreCase) || a.Equals("-json", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--json-path requires a value");
                jsonPath = args[++i];
            }
        }
    }

    /// <summary>
    /// Embeds given batch of contents and uploads corresponding SearchDocument batch to Azure AI Search.
    /// </summary>
    /// <param name="http">HttpClient for REST calls</param>
    /// <param name="searchClient">Azure SearchClient for uploading</param>
    /// <param name="settings">Global settings/configuration</param>
    /// <param name="embeddingInputs">Batched content strings for embedding</param>
    /// <param name="pendingDocs">Documents to upload (to be vectorized)</param>
    /// <returns>The number of uploaded docs (should equal batch size)</returns>
    private static async Task<int> EmbedAndUploadBatchAsync(HttpClient http, SearchClient searchClient, AppSettings settings, List<string> embeddingInputs, List<SearchDocument> pendingDocs)
    {
        // Get embeddings for the batch
        var embeddings = await GetEmbeddingsWithRetryAsync(http, settings, embeddingInputs);
        if (embeddings.Count != pendingDocs.Count)
        {
            throw new InvalidOperationException($"Embeddings count ({embeddings.Count}) does not match documents count ({pendingDocs.Count}).");
        }

        // Attach vector to each doc
        for (int i = 0; i < pendingDocs.Count; i++)
        {
            pendingDocs[i]["contentVector"] = embeddings[i];
        }

        // Upload to Azure AI Search
        var batch = IndexDocumentsBatch.Upload(pendingDocs);
        var options = new IndexDocumentsOptions { ThrowOnAnyError = true };
        var result = await searchClient.IndexDocumentsAsync(batch, options);
        return pendingDocs.Count;
    }

    /// <summary>
    /// Requests OpenAI embeddings for input batch, with transient retry/backoff on errors.
    /// </summary>
    /// <param name="http">HttpClient for REST calls</param>
    /// <param name="settings">Global settings/configuration</param>
    /// <param name="inputs">List of input texts to embed</param>
    /// <returns>List of embeddings (each is a float vector)</returns>
    private static async Task<List<IList<float>>> GetEmbeddingsWithRetryAsync(HttpClient http, AppSettings settings, List<string> inputs)
    {
        const int maxRetries = 5;
        int attempt = 0;
        while (true)
        {
            try
            {
                var uri = $"{settings.AzureOpenAiEndpoint.TrimEnd('/')}/openai/deployments/{settings.EmbeddingDeployment}/embeddings?api-version={settings.AzureOpenAiApiVersion}";
                using var req = new HttpRequestMessage(HttpMethod.Post, uri);
                req.Headers.Add("api-key", settings.AzureOpenAiApiKey);
                var payload = new EmbeddingsRequest { Input = inputs };
                req.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp = await http.SendAsync(req);
                string respContent = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                {
                    throw new RequestFailedException((int)resp.StatusCode, $"Embeddings request failed: {(int)resp.StatusCode} {resp.ReasonPhrase}. Body: {respContent}");
                }
                var eresp = System.Text.Json.JsonSerializer.Deserialize<EmbeddingsResponse>(respContent, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (eresp?.Data == null)
                {
                    throw new InvalidOperationException("Embeddings response missing data.");
                }
                var list = new List<IList<float>>(eresp.Data.Count);
                foreach (var item in eresp.Data.OrderBy(d => d.Index))
                {
                    list.Add(item.Embedding);
                }
                return list;
            }
            catch (RequestFailedException ex) when (IsTransient(ex) && attempt < maxRetries)
            {
                attempt++;
                int delayMs = 1000 * attempt * attempt; // quadratic backoff
                Console.WriteLine($"Transient error from embeddings API (attempt {attempt}/{maxRetries}): {ex.Message}. Retrying in {delayMs}ms...");
                await Task.Delay(delayMs);
            }
        }
    }

    /// <summary>
    /// Determines if an exception is considered transient and safe to retry.
    /// </summary>
    /// <param name="ex">Azure REST error</param>
    /// <returns>True if transient, false if permanent</returns>
    private static bool IsTransient(RequestFailedException ex)
    {
        // Handle typical transient statuses e.g. 429, 500, 502, 503, 504
        return ex.Status == 429 || (ex.Status >= 500 && ex.Status < 600);
    }

    // DTOs for Embeddings REST (shape for OpenAI REST requests/responses)
    /// <summary>
    /// Request payload sent to OpenAI Embeddings API.
    /// </summary>
    private sealed class EmbeddingsRequest
    {
        /// <summary>
        /// Texts to embed
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("input")]
        public List<string> Input { get; set; } = new();
    }

    /// <summary>
    /// Response from OpenAI Embeddings API.
    /// </summary>
    private sealed class EmbeddingsResponse
    {
        /// <summary>
        /// Data returned for each embedding.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("data")]
        public List<EmbeddingData> Data { get; set; } = new();
    }

    /// <summary>
    /// Holds embedding result for a single input text.
    /// </summary>
    private sealed class EmbeddingData
    {
        /// <summary>
        /// Index of input in batch.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("index")]
        public int Index { get; set; }
        /// <summary>
        /// Embedding vector for input text.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("embedding")]
        public List<float> Embedding { get; set; } = new();
    }

    /// <summary>
    /// Probes the embedding API to get the vector dimensionality for the selected model.
    /// </summary>
    /// <param name="http">HttpClient for REST calls</param>
    /// <param name="settings">Global settings/configuration</param>
    /// <returns>The vector dimension count</returns>
    private static async Task<int> DetectEmbeddingDimensionsAsync(HttpClient http, AppSettings settings)
    {
        var dims = await GetEmbeddingsWithRetryAsync(http, settings, new List<string> { "dimension probe" });
        var dim = dims[0].Count;
        if (dim <= 0) throw new InvalidOperationException("Embedding dimension detection failed.");
        return dim;
    }

    /// <summary>
    /// Crops input text to the specified max char length, if needed.
    /// </summary>
    /// <param name="text">Input text</param>
    /// <param name="maxChars">Maximum allowed length</param>
    /// <returns>Truncated text</returns>
    private static string TruncateForEmbedding(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        return text.AsSpan(0, maxChars).ToString();
    }

    /// <summary>
    /// Sanitizes column names for Azure Search: removes illegal chars, enforces max length, prefixes if starts with digit.
    /// </summary>
    /// <param name="name">Original field name</param>
    /// <returns>Sanitized field name</returns>
    private static string SanitizeFieldName(string name)
    {
        string s = Regex.Replace(name.Trim(), "[^A-Za-z0-9_]", "_");
        if (string.IsNullOrWhiteSpace(s)) s = "field";
        if (char.IsDigit(s[0])) s = "f_" + s;
        // Azure Search field name max length is 128
        if (s.Length > 120) s = s.Substring(0, 120);
        return s;
    }

    /// <summary>
    /// Reads JSON data from file and returns as JsonElement array.
    /// </summary>
    /// <param name="jsonPath">Path to JSON file</param>
    /// <returns>Array of JSON elements</returns>
    private static async Task<JsonElement> ReadJsonDataAsync(string jsonPath)
    {
        using var stream = File.OpenRead(jsonPath);
        var jsonDocument = await JsonDocument.ParseAsync(stream);
        return jsonDocument.RootElement.Clone();
    }

    /// <summary>
    /// Extracts headers from JSON data and creates sanitized field map.
    /// </summary>
    /// <param name="jsonData">JSON array data</param>
    /// <returns>Tuple of original headers and sanitized mapping</returns>
    private static (List<string> headers, Dictionary<string, string> sanitizedMap) GetJsonHeaders(JsonElement jsonData)
    {
        var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        
        // Get all unique property names from the JSON array
        if (jsonData.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in jsonData.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        headers.Add(property.Name);
                    }
                }
            }
        }
        
        var headerList = headers.ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        
        foreach (var h in headerList)
        {
            var s = SanitizeFieldName(h);
            // Ensure uniqueness after sanitization
            string unique = s;
            int i = 1;
            while (map.Values.Contains(unique, StringComparer.OrdinalIgnoreCase))
            {
                unique = $"{s}_{i++}";
            }
            map[h] = unique;
        }
        
        return (headerList, map);
    }

    /// <summary>
    /// Ensures the Azure Search index exists, creating it if missing.
    /// </summary>
    /// <param name="indexClient">Azure SearchIndexClient</param>
    /// <param name="indexName">Index name</param>
    /// <param name="sanitizedFieldNames">Field names for document schema</param>
    /// <param name="vectorDimensions">Dimensions for embedding vector field</param>
    private static async Task EnsureIndexAsync(SearchIndexClient indexClient, string indexName, List<string> sanitizedFieldNames, int vectorDimensions)
    {
        // Always create or update to ensure schema changes are applied.
        Console.WriteLine($"Ensuring index '{indexName}' (create or update)...");
        var index = BuildIndex(indexName, sanitizedFieldNames, vectorDimensions);
        await indexClient.CreateOrUpdateIndexAsync(index);
    }

    /// <summary>
    /// Checks if an Azure Search index exists.
    /// </summary>
    /// <param name="client">Azure SearchIndexClient</param>
    /// <param name="indexName">Index name</param>
    /// <returns>True if exists, false if not</returns>
    private static async Task<bool> IndexExistsAsync(SearchIndexClient client, string indexName)
    {
        try
        {
            await client.GetIndexAsync(indexName);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds an Azure Search index schema definition including only required fields.
    /// </summary>
    /// <param name="indexName">Target index name</param>
    /// <param name="sanitizedFieldNames">Field names from data (not used anymore)</param>
    /// <param name="vectorDimensions">Vector dimensions for embedding field</param>
    /// <returns>SearchIndex definition object</returns>
    private static SearchIndex BuildIndex(string indexName, List<string> sanitizedFieldNames, int vectorDimensions)
    {
        // Define a minimal, search-optimized schema:
        // - 'content' holds aggregated textual data for full-text and semantic search.
        // - 'contentVector' stores embeddings enabling vector similarity queries.
        // - Grouping metadata fields (rowStart/rowEnd/groupIndex) support filtering and diagnostics.
        // - 'rows_json' provides raw row retrieval content without being searchable.
        var fields = new List<SearchField>
        {
            new SimpleField("id", SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
            new SearchableField("content") { IsFilterable = false, IsSortable = false, IsFacetable = false, AnalyzerName = LexicalAnalyzerName.EnLucene },
            new SimpleField("source", SearchFieldDataType.String) { IsFilterable = true, IsSortable = false, IsFacetable = false },
            // Legacy single-row indicator (now set to group start row)
            new SimpleField("rowNumber", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            // Grouping metadata
            new SimpleField("groupIndex", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            new SimpleField("rowStart", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            new SimpleField("rowEnd", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            new SimpleField("documentRowCount", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            // Raw rows JSON for retrieval (not searchable)
            new SimpleField("rows_json", SearchFieldDataType.String) { IsFilterable = false, IsSortable = false, IsFacetable = false },
            new SearchField("contentVector", SearchFieldDataType.Collection(SearchFieldDataType.Single))
            {
                VectorSearchDimensions = vectorDimensions,
                VectorSearchProfileName = "myHnswProfile"
            }
        };

        // NOTE: We no longer add individual column fields since the data is aggregated into the content field

        var index = new SearchIndex(indexName!)
        {
            Fields = fields!,
            VectorSearch = new VectorSearch
            {
                // Default HNSW algorithm and profile
                Algorithms = { new HnswAlgorithmConfiguration("hnsw-default") },
                Profiles = { new VectorSearchProfile("myHnswProfile", "hnsw-default") }
            },
            SemanticSearch = new SemanticSearch
            {
                Configurations =
                {
                    new SemanticConfiguration(
                        name: "default",
                        prioritizedFields: new SemanticPrioritizedFields
                        {
                            TitleField = new Azure.Search.Documents.Indexes.Models.SemanticField("content")!,
                            ContentFields = { new Azure.Search.Documents.Indexes.Models.SemanticField("content")! }
                        }
                    )
                }
            }
        };

        return index;
    }

    /// <summary>
    /// Creates summary documents that aggregate statistics for better LLM understanding.
    /// Automatically detects all string fields and generates top-N value counts.
    /// </summary>
    private static Task<List<SearchDocument>> CreateSummaryDocumentsAsync(JsonElement jsonData, AppSettings settings)
    {
        var summaryDocs = new List<SearchDocument>();
        
        // Track value counts per field (schema-agnostic)
        var fieldValueCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        int totalRecords = 0;
        
        if (jsonData.ValueKind == JsonValueKind.Array)
        {
            foreach (var record in jsonData.EnumerateArray())
            {
                totalRecords++;
                
                foreach (var property in record.EnumerateObject())
                {
                    string? value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
                    
                    if (string.IsNullOrWhiteSpace(value))
                        continue;
                    
                    // Initialize field counter if needed
                    if (!fieldValueCounts.TryGetValue(property.Name, out var valueCounts))
                    {
                        valueCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        fieldValueCounts[property.Name] = valueCounts;
                    }
                    
                    valueCounts[value] = valueCounts.GetValueOrDefault(value, 0) + 1;
                }
            }
        }
        
        // Create a single summary document with statistics for all fields
        var summary = new StringBuilder();
        summary.AppendLine("Data Statistics Summary");
        summary.AppendLine($"\nTotal records in dataset: {totalRecords:N0}");
        summary.AppendLine($"Total fields detected: {fieldValueCounts.Count}\n");
        
        foreach (var (fieldName, valueCounts) in fieldValueCounts.OrderBy(f => f.Key))
        {
            // Skip fields with too many unique values (likely IDs or free-text)
            int uniqueCount = valueCounts.Count;
            if (uniqueCount > totalRecords * 0.5 && uniqueCount > 100)
            {
                summary.AppendLine($"\n{fieldName}: {uniqueCount:N0} unique values (high cardinality - likely identifier or free-text)");
                continue;
            }
            
            var topValues = valueCounts.OrderByDescending(x => x.Value).Take(10).ToList();
            
            summary.AppendLine($"\n{fieldName} (Top values):");
            foreach (var (value, count) in topValues)
            {
                double percentage = (count * 100.0) / Math.Max(totalRecords, 1);
                summary.AppendLine($"  - {value}: {count:N0} ({percentage:F1}%)");
            }
            
            if (uniqueCount > 10)
            {
                summary.AppendLine($"  ... and {uniqueCount - 10:N0} more unique values");
            }
        }
        
        summaryDocs.Add(new SearchDocument
        {
            ["id"] = "summary-field-statistics",
            ["content"] = summary.ToString(),
            ["source"] = "Aggregated Statistics",
            ["groupIndex"] = -1,
            ["rowStart"] = 0,
            ["rowEnd"] = totalRecords,
            ["documentRowCount"] = totalRecords,
            ["rowNumber"] = 0,
            ["rows_json"] = "{}"  // Empty JSON for summary docs
        });
        
        return Task.FromResult(summaryDocs);
    }

    /// <summary>
    /// Entrypoint for the ingestion utility.
    /// This ensures configuration diagnostics are printed and real config loading is used.
    /// </summary>
    static async Task Main(string[] args)
    {
        Environment.Exit(await RunIngestionAsync(args));
    }
}
