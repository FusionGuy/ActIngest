using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using CsvHelper;

namespace ActIngest;

/// <summary>
/// Main program class for ingesting CSV data into Azure AI Search using OpenAI embeddings.
/// </summary>
internal class Program
{
    /// <summary>
    /// Entry point for the ingestion utility. Reads CSV, detects dimensions, ensures index,
    /// and streams batch ingestion w/ embedding calls.
    /// Returns exit code.
    /// </summary>
    /// <param name="args">Command-line arguments (not used)</param>
    /// <returns>Exit code: 0 for success, 1 for error</returns>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            // Load configuration from environment variables.
            var settings = AppSettings.FromEnvironment();

            // Check for '-report' command-line argument
            if (args.Any(a => a.Equals("-report", StringComparison.OrdinalIgnoreCase)))
            {
                await GenerateTheftRecoveryReport(settings.CsvPath);
                return 0;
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

            // Inspect CSV headers and build sanitized field map
            // Read/inspect header columns from CSV to build field map for indexing.
            Console.WriteLine($"Reading CSV headers from {settings.CsvPath} ...");
            var (originalHeaders, sanitizedMap) = ReadCsvHeaders(settings.CsvPath);
            Console.WriteLine($"Found {originalHeaders.Count} columns.");

            // Ensure / create the Azure AI Search index
            // Create the Azure AI Search index if it does not exist.
            await EnsureIndexAsync(indexClient, settings.IndexName, sanitizedMap.Values.ToList(), embeddingDimensions);

            // Ingest rows in batches: read CSV streaming, create content text, embed, and upload
            // Parameters for batching ingest.
            int batchSize = settings.BatchSize;
            int maxRows = settings.MaxRows ?? int.MaxValue;
            Console.WriteLine($"Starting ingestion in batches of {batchSize}{(settings.MaxRows.HasValue ? $", max rows: {settings.MaxRows}" : string.Empty)}...");

            var embeddingInputs = new List<string>(batchSize);
            var pendingDocs = new List<SearchDocument>(batchSize);
            int rowNumber = 0;
            int totalUploaded = 0;

            // Main CSV ingestion loop: read, preprocess, batch for embedding/upload
            using (var reader = new StreamReader(settings.CsvPath))
            using (var csv = new CsvReader(reader, CultureInfo.InvariantCulture))
            {
                csv.Read();
                csv.ReadHeader();
                var headers = csv.HeaderRecord ?? Array.Empty<string>();
                while (csv.Read())
                {
                    if (rowNumber >= maxRows) break;
                    rowNumber++;

                    // Build content and document
                    var contentBuilder = new StringBuilder();
                    var doc = new SearchDocument();

                    // Populate document fields and build concatenated content for embedding.
                    foreach (var original in headers)
                    {
                        var value = csv.GetField(original);
                        var sanitized = sanitizedMap[original];
                        doc[sanitized] = value ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            contentBuilder.Append(original).Append(": ").Append(value).Append('\n');
                        }
                    }

                    string content = contentBuilder.ToString().Trim();
                    if (string.IsNullOrEmpty(content))
                    {
                        // skip empty rows
                        continue;
                    }

                    // Create a stable id based on file name and row number
                    string fileName = Path.GetFileNameWithoutExtension(settings.CsvPath);
                    string id = $"{fileName}-{rowNumber}";
                    doc["id"] = id;
                    doc["content"] = content;
                    doc["source"] = Path.GetFullPath(settings.CsvPath);
                    doc["rowNumber"] = rowNumber;

                    // Collect content for embedding and the constructed SearchDocument for batch
                    embeddingInputs.Add(TruncateForEmbedding(content, settings.MaxContentChars));
                    pendingDocs.Add(doc);

                    // Upload batch if ready
                    if (embeddingInputs.Count >= batchSize)
                    {
                        totalUploaded += await EmbedAndUploadBatchAsync(http, searchClient, settings, embeddingInputs, pendingDocs);
                        embeddingInputs.Clear();
                        pendingDocs.Clear();
                        Console.WriteLine($"Uploaded so far: {totalUploaded} documents.");
                    }
                }
            }

            // Final partial batch
            if (embeddingInputs.Count > 0)
            {
                int uploaded = await EmbedAndUploadBatchAsync(http, searchClient, settings, embeddingInputs, pendingDocs);
                totalUploaded += uploaded;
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
    /// Generates a grid-based summarization report for vehicle theft/recovery statistics.
    /// </summary>
    /// <param name="csvPath">Path to the CSV dataset.</param>
    private static async Task GenerateTheftRecoveryReport(string csvPath)
    {
        // Use CsvHelper for reading the CSV file
        using var reader = new StreamReader(csvPath);
        using var csv = new CsvHelper.CsvReader(reader, CultureInfo.InvariantCulture);

        // Use StringBuilder for report content
        var sb = new System.Text.StringBuilder();

        // Read headers
        await csv.ReadAsync();
        csv.ReadHeader();
        var headers = csv.HeaderRecord ?? Array.Empty<string>();

        // Indices for target fields
        var theftCityIdx = Array.FindIndex(headers, h => h.Contains("Theft City", StringComparison.OrdinalIgnoreCase));
        var theftAreaIdx = Array.FindIndex(headers, h => h.Contains("Theft Area", StringComparison.OrdinalIgnoreCase));
        var theftStateIdx = Array.FindIndex(headers, h => h.Contains("Theft State", StringComparison.OrdinalIgnoreCase));
        var makeIdx = Array.FindIndex(headers, h => h.Equals("Make", StringComparison.OrdinalIgnoreCase));
        var modelIdx = Array.FindIndex(headers, h => h.Equals("Model", StringComparison.OrdinalIgnoreCase));
        var yearIdx = Array.FindIndex(headers, h => h.Equals("Year", StringComparison.OrdinalIgnoreCase));
        var colorIdx = Array.FindIndex(headers, h => h.Equals("Color", StringComparison.OrdinalIgnoreCase));
        var vinIdx = Array.FindIndex(headers, h => h.Equals("VIN", StringComparison.OrdinalIgnoreCase));
        var recoveryDateIdx = Array.FindIndex(headers, h => h.Contains("Recovery Date", StringComparison.OrdinalIgnoreCase));
        var theftDateIdx = Array.FindIndex(headers, h => h.Contains("Theft Date", StringComparison.OrdinalIgnoreCase));
        var theftStateIdx2 = theftStateIdx; // For table consistency

        // Summary structures
        var totalThefts = 0;
        var recoveredTotal = 0;
        var cityStats = new Dictionary<string, (int thefts, int recoveries, Dictionary<string, int> carModelCounts, List<(string? state, string? vin, string? make, string? model, string? year, string? color, bool recovered)>)>(StringComparer.OrdinalIgnoreCase);

        // NEW: Per-location, per-year theft count for projection
        var locationYearThefts = new Dictionary<string, SortedDictionary<int, int>>(StringComparer.OrdinalIgnoreCase);

        // Grid analysis
        while (await csv.ReadAsync())
        {
            totalThefts++;
            string city = theftCityIdx >= 0 ? csv.GetField(theftCityIdx) ?? "" : "";
            string area = theftAreaIdx >= 0 ? csv.GetField(theftAreaIdx) ?? "" : "";
            string state = theftStateIdx >= 0 ? csv.GetField(theftStateIdx) ?? "" : "";
            string make = makeIdx >= 0 ? csv.GetField(makeIdx) ?? "" : "";
            string model = modelIdx >= 0 ? csv.GetField(modelIdx) ?? "" : "";
            string year = yearIdx >= 0 ? csv.GetField(yearIdx) ?? "" : "";
            string color = colorIdx >= 0 ? csv.GetField(colorIdx) ?? "" : "";
            string vin = vinIdx >= 0 ? csv.GetField(vinIdx) ?? "" : "";
            string keyLocation = !string.IsNullOrWhiteSpace(area) ? area : (!string.IsNullOrWhiteSpace(city) ? city : state);

            if (string.IsNullOrWhiteSpace(keyLocation)) keyLocation = "Unknown";

            // Parse theft year for projection
            int theftYear = 0;
            if (theftDateIdx >= 0)
            {
                var theftDateStr = csv.GetField(theftDateIdx);
                if (!string.IsNullOrWhiteSpace(theftDateStr) &&
                    DateTime.TryParse(theftDateStr, out var theftDate))
                {
                    theftYear = theftDate.Year;
                }
            }
            if (theftYear > 0)
            {
                if (!locationYearThefts.TryGetValue(keyLocation, out var yearMap))
                    yearMap = locationYearThefts[keyLocation] = new SortedDictionary<int, int>();
                if (!yearMap.ContainsKey(theftYear))
                    yearMap[theftYear] = 0;
                yearMap[theftYear]++;
            }

            bool isRecovered = recoveryDateIdx >= 0 && !string.IsNullOrWhiteSpace(csv.GetField(recoveryDateIdx));
            if (isRecovered)
                recoveredTotal++;

            if (!cityStats.TryGetValue(keyLocation, out var stats))
                stats = (0, 0, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), new List<(string?, string?, string?, string?, string?, string?, bool)>());
            stats.thefts++;
            if (isRecovered)
                stats.recoveries++;

            string makeModel = $"{make} {model}".Trim();
            if (!string.IsNullOrWhiteSpace(makeModel))
            {
                if (!stats.carModelCounts.ContainsKey(makeModel))
                    stats.carModelCounts[makeModel] = 0;
                stats.carModelCounts[makeModel]++;
            }
            // Add this theft to detail list
            stats.Item4.Add((state, vin, make, model, year, color, isRecovered));
            cityStats[keyLocation] = stats;
        }

        // Output markdown grid report to StringBuilder
        sb.AppendLine("# Vehicle Theft and Recovery Statistics Report\n");
        sb.AppendLine("| Location               | State      | Total Thefts | % Recovered | Most Stolen Make/Model | Recovery Rate |");
        sb.AppendLine("|------------------------|------------|--------------|-------------|------------------------|---------------|");
        // Find most recent year in any location
        int maxYear = locationYearThefts.Values.SelectMany(d => d.Keys).DefaultIfEmpty().Max();
        int nextYear = maxYear > 0 ? maxYear + 1 : DateTime.UtcNow.Year + 1;

        foreach (var (location, stats) in cityStats.OrderByDescending(kv => kv.Value.thefts).Take(25))
        {
            var mostStolen = stats.carModelCounts.OrderByDescending(c => c.Value).FirstOrDefault();
            var percentRecovered = stats.thefts > 0 ? (stats.recoveries * 100.0 / stats.thefts) : 0;
            var firstState = stats.Item4.FirstOrDefault().state ?? "";

            // Projected thefts calculation for next year removed per user request.

            sb.AppendLine($"| {location,-22} | {firstState,-10} | {stats.thefts,12} | {percentRecovered,11:N1}% | {mostStolen.Key ?? "N/A",-22} | {percentRecovered,11:N1}% |");
        }

        sb.AppendLine("\n## Per-Location Vehicle Details (sampled, max 10 per location):\n");
        sb.AppendLine("| Location | State | VIN | Make | Model | Year | Color | Recovered |");
        sb.AppendLine("|----------|-------|-----|------|-------|------|-------|-----------|");
        foreach (var (location, stats) in cityStats.OrderByDescending(kv => kv.Value.thefts).Take(25))
        {
            foreach (var detail in stats.Item4.Take(10)) // Up to 10 samples per location
            {
                sb.AppendLine($"| {location} | {detail.state ?? ""} | {detail.vin ?? ""} | {detail.make ?? ""} | {detail.model ?? ""} | {detail.year ?? ""} | {detail.color ?? ""} | {(detail.recovered ? "Yes" : "No")} |");
            }
        }

        sb.AppendLine("\n## Overall Statistics:\n");
        sb.AppendLine($"- Total thefts: {totalThefts}");
        sb.AppendLine($"- Total recovered: {recoveredTotal}");
        sb.AppendLine($"- Global recovery percentage: {((recoveredTotal * 100.0) / (totalThefts > 0 ? totalThefts : 1)):N2}%\n");

        sb.AppendLine("## Notes for LLM trainers:");
        sb.AppendLine("- All statistics computed per location are based on area, city, or state in priority order.");
        sb.AppendLine("- Most stolen vehicle make/model is shown per location.");
        sb.AppendLine("- Recovery percentage: how many stolen vehicles in this area were recovered.");
        sb.AppendLine("- The per-location detail table includes VIN, color, year, and recovered status fields, for 10 representative vehicles per area.");
        sb.AppendLine("- This table can be used to answer complex LLM queries such as recovery rate in a location, most commonly stolen model per area, or trends if computed over time.");

        // Write report to file in program root directory
        var reportPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TheftRecoveryReport.md");
        File.WriteAllText(reportPath, sb.ToString());

        // Print report location
        Console.WriteLine($"Report has been generated: {reportPath}");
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
    /// Reads the header row from the CSV file and generates a mapping from original column name to a sanitized, unique index field name for Azure Search.
    /// </summary>
    /// <param name="csvPath">CSV file path</param>
    /// <returns>Tuple of original headers and sanitized mapping</returns>
    private static (List<string> headers, Dictionary<string, string> sanitizedMap) ReadCsvHeaders(string csvPath)
    {
        using var reader = new StreamReader(csvPath);
        using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
        csv.Read();
        csv.ReadHeader();
        var headers = csv.HeaderRecord?.ToList() ?? new List<string>();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in headers)
        {
            var s = SanitizeFieldName(h);
            // Ensure uniqueness after sanitization
            string unique = s;
            int i = 1;
            while (map.Values.Contains(unique))
            {
                unique = $"{s}_{i++}";
            }
            map[h] = unique;
        }
        return (headers, map);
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
    /// Ensures the Azure Search index exists, creating it if missing.
    /// </summary>
    /// <param name="indexClient">Azure SearchIndexClient</param>
    /// <param name="indexName">Index name</param>
    /// <param name="sanitizedFieldNames">Field names for document schema</param>
    /// <param name="vectorDimensions">Dimensions for embedding vector field</param>
    private static async Task EnsureIndexAsync(SearchIndexClient indexClient, string indexName, List<string> sanitizedFieldNames, int vectorDimensions)
    {
        bool exists = await IndexExistsAsync(indexClient, indexName);
        if (!exists)
        {
            Console.WriteLine($"Creating index '{indexName}'...");
            var index = BuildIndex(indexName, sanitizedFieldNames, vectorDimensions);
            await indexClient.CreateOrUpdateIndexAsync(index);
        }
        else
        {
            Console.WriteLine($"Index '{indexName}' already exists. Skipping creation.");
        }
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
    /// Builds an Azure Search index schema definition including required fields and CSV columns.
    /// </summary>
    /// <param name="indexName">Target index name</param>
    /// <param name="sanitizedFieldNames">Field names from CSV</param>
    /// <param name="vectorDimensions">Vector dimensions for embedding field</param>
    /// <returns>SearchIndex definition object</returns>
    private static SearchIndex BuildIndex(string indexName, List<string> sanitizedFieldNames, int vectorDimensions)
    {
        var fields = new List<SearchField>
        {
            new SimpleField("id", SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
            new SearchableField("content") { IsFilterable = false, IsSortable = false, IsFacetable = false, AnalyzerName = LexicalAnalyzerName.EnLucene },
            new SimpleField("source", SearchFieldDataType.String) { IsFilterable = true, IsSortable = false, IsFacetable = false },
            new SimpleField("rowNumber", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true, IsFacetable = false },
            new SearchField("contentVector", SearchFieldDataType.Collection(SearchFieldDataType.Single))
            {
                VectorSearchDimensions = vectorDimensions,
                VectorSearchProfileName = "myHnswProfile"
            }
        };

        // Add original CSV columns as filterable string fields
        foreach (var f in sanitizedFieldNames)
        {
            if (f.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                f.Equals("content", StringComparison.OrdinalIgnoreCase) ||
                f.Equals("source", StringComparison.OrdinalIgnoreCase) ||
                f.Equals("rowNumber", StringComparison.OrdinalIgnoreCase) ||
                f.Equals("contentVector", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            fields.Add(new SimpleField(f, SearchFieldDataType.String) { IsFilterable = true, IsSortable = false, IsFacetable = false });
        }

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
}
