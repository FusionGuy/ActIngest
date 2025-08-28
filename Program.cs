using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using Azure;
using ClosedXML.Excel;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using CsvHelper;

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
        ParseCommandLine(args, out int? cliBatchSize, out int? cliRowsPerDoc, out int? cliMaxRows, out string? cliJsonPath, out bool reportMode);

            // Load configuration from environment variables and optional JSON.
            var settings = AppSettings.FromEnvironment();

        // Apply command-line overrides (if provided)
        settings.ApplyOverrides(cliJsonPath, cliBatchSize, cliRowsPerDoc, cliMaxRows);

        // Validate existence of required JSON source file after overrides are applied.
        if (!File.Exists(settings.JsonPath))
        {
            throw new FileNotFoundException($"JSON_PATH '{settings.JsonPath}' does not exist.");
        }

        // Handle optional report mode
        if (reportMode)
        {
            await GenerateTheftRecoveryReport(settings.JsonPath);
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

                // Build a more semantic, searchable text for this row
                var rowContent = new StringBuilder();
                var rowDict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                
                // Extract key fields for better semantic understanding
                string? make = null, model = null, year = null, color = null, vin = null;
                string? theftCity = null, theftState = null, theftDate = null;
                string? recoveryDate = null, activeStatus = null;
                
                foreach (var property in record.EnumerateObject())
                {
                    string? value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
                    rowDict[property.Name] = value;
                    
                    // Capture key fields
                    if (property.Name.Equals("Make", StringComparison.OrdinalIgnoreCase)) make = value;
                    else if (property.Name.Equals("Model", StringComparison.OrdinalIgnoreCase)) model = value;
                    else if (property.Name.Equals("Year", StringComparison.OrdinalIgnoreCase)) year = value;
                    else if (property.Name.Equals("Color", StringComparison.OrdinalIgnoreCase)) color = value;
                    else if (property.Name.Equals("VIN", StringComparison.OrdinalIgnoreCase)) vin = value;
                    else if (property.Name.Contains("Theft City", StringComparison.OrdinalIgnoreCase)) theftCity = value;
                    else if (property.Name.Contains("Theft State", StringComparison.OrdinalIgnoreCase)) theftState = value;
                    else if (property.Name.Contains("Theft Date", StringComparison.OrdinalIgnoreCase)) theftDate = value;
                    else if (property.Name.Contains("Recovery Date", StringComparison.OrdinalIgnoreCase)) recoveryDate = value;
                    else if (property.Name.Contains("Active Status", StringComparison.OrdinalIgnoreCase)) activeStatus = value;
                }
                
                // Build a more natural language representation
                if (!string.IsNullOrWhiteSpace(make) || !string.IsNullOrWhiteSpace(model))
                {
                    rowContent.Append("Vehicle theft record: ");
                    
                    // Vehicle description
                    if (!string.IsNullOrWhiteSpace(year)) rowContent.Append(year).Append(" ");
                    if (!string.IsNullOrWhiteSpace(color)) rowContent.Append(color).Append(" ");
                    if (!string.IsNullOrWhiteSpace(make)) rowContent.Append(make).Append(" ");
                    if (!string.IsNullOrWhiteSpace(model)) rowContent.Append(model);
                    
                    // VIN if available
                    if (!string.IsNullOrWhiteSpace(vin)) rowContent.Append(" (VIN: ").Append(vin).Append(")");
                    
                    // Theft information
                    if (!string.IsNullOrWhiteSpace(theftDate) || !string.IsNullOrWhiteSpace(theftCity))
                    {
                        rowContent.Append(" was stolen");
                        if (!string.IsNullOrWhiteSpace(theftDate)) rowContent.Append(" on ").Append(theftDate);
                        if (!string.IsNullOrWhiteSpace(theftCity)) rowContent.Append(" in ").Append(theftCity);
                        if (!string.IsNullOrWhiteSpace(theftState)) rowContent.Append(", ").Append(theftState);
                    }
                    
                    // Recovery information
                    if (!string.IsNullOrWhiteSpace(recoveryDate))
                    {
                        rowContent.Append(". The vehicle was recovered on ").Append(recoveryDate);
                    }
                    else
                    {
                        rowContent.Append(". The vehicle has not been recovered");
                    }
                    
                    rowContent.Append(".\n\n");
                }
                
                // Also include structured data for completeness
                rowContent.Append("Details: ");
                foreach (var property in record.EnumerateObject())
                {
                    string? value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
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
                    currentSummaryInputs.Add(TruncateForEmbedding(doc["content"].ToString(), settings.MaxContentChars));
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
    ///   -report
    /// </summary>
    private static void ParseCommandLine(string[] args, out int? batchSize, out int? rowsPerDoc, out int? maxRows, out string? jsonPath, out bool report)
    {
        batchSize = null;
        rowsPerDoc = null;
        maxRows = null;
        jsonPath = null;
        report = false;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.Equals("-report", StringComparison.OrdinalIgnoreCase))
            {
                report = true;
            }
            else if (a.Equals("--batch-size", StringComparison.OrdinalIgnoreCase) || a.Equals("-b", StringComparison.OrdinalIgnoreCase))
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
    /// Generates a grid-based summarization report for vehicle theft/recovery statistics.
    /// </summary>
    /// <param name="jsonPath">Path to the JSON dataset.</param>
    private static async Task GenerateTheftRecoveryReport(string jsonPath)
    {
        // Read JSON file
        var jsonData = await ReadJsonDataAsync(jsonPath);

        // Use StringBuilder for report content
        var sb = new System.Text.StringBuilder();

        // Summary structures
        var totalThefts = 0;
        var recoveredTotal = 0;
        var cityStats = new Dictionary<string, (int thefts, int recoveries, Dictionary<string, int> carModelCounts, List<(string? state, string? vin, string? make, string? model, string? year, string? color, bool recovered)>)>(StringComparer.OrdinalIgnoreCase);

        // Per-location, per-year theft count for projection
        var locationYearThefts = new Dictionary<string, SortedDictionary<int, int>>(StringComparer.OrdinalIgnoreCase);

        // Process JSON array
        if (jsonData.ValueKind == JsonValueKind.Array)
        {
            foreach (var record in jsonData.EnumerateArray())
            {
                totalThefts++;
                
                // Extract field values from JSON
                string GetFieldValue(JsonElement element, string fieldName)
                {
                    foreach (var prop in element.EnumerateObject())
                    {
                        if (prop.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase) ||
                            prop.Name.Contains(fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            return prop.Value.ValueKind == JsonValueKind.Null ? "" : prop.Value.ToString();
                        }
                    }
                    return "";
                }
                
                string city = GetFieldValue(record, "Theft City");
                string area = GetFieldValue(record, "Theft Area");
                string state = GetFieldValue(record, "Theft State");
                string make = GetFieldValue(record, "Make");
                string model = GetFieldValue(record, "Model");
                string year = GetFieldValue(record, "Year");
                string color = GetFieldValue(record, "Color");
                string vin = GetFieldValue(record, "VIN");
                string recoveryDate = GetFieldValue(record, "Recovery Date");
                string theftDateStr = GetFieldValue(record, "Theft Date");
                
                string keyLocation = !string.IsNullOrWhiteSpace(area) ? area : (!string.IsNullOrWhiteSpace(city) ? city : state);
                if (string.IsNullOrWhiteSpace(keyLocation)) keyLocation = "Unknown";

                // Parse theft year for projection
                int theftYear = 0;
                if (!string.IsNullOrWhiteSpace(theftDateStr) && DateTime.TryParse(theftDateStr, out var theftDate))
                {
                    theftYear = theftDate.Year;
                }
                if (theftYear > 0)
                {
                    if (!locationYearThefts.TryGetValue(keyLocation, out var yearMap))
                        yearMap = locationYearThefts[keyLocation] = new SortedDictionary<int, int>();
                    if (!yearMap.ContainsKey(theftYear))
                        yearMap[theftYear] = 0;
                    yearMap[theftYear]++;
                }

                bool isRecovered = !string.IsNullOrWhiteSpace(recoveryDate);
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
        }

        // Output markdown grid report to StringBuilder
        sb.AppendLine("# Vehicle Theft and Recovery Statistics Report\n");
        sb.AppendLine("| Location               | State      | Total Thefts | Most Stolen Make/Model | Recovery Rate |");
        sb.AppendLine("|------------------------|------------|--------------|-------------|------------------------|---------------|");

        // Find most recent year in any location
        int maxYear = locationYearThefts.Values.SelectMany(d => d.Keys).DefaultIfEmpty().Max();
        int nextYear = maxYear > 0 ? maxYear + 1 : DateTime.UtcNow.Year + 1;

        var topLocations = cityStats.OrderByDescending(kv => kv.Value.thefts).Take(25).ToList();

        foreach (var (location, stats) in topLocations)
        {
            var percentRecovered = stats.thefts > 0 ? (stats.recoveries * 100.0 / stats.thefts) : 0;
            var firstState = stats.Item4.FirstOrDefault().state ?? "";
            var mostStolenKey = stats.carModelCounts.Count > 0
                ? stats.carModelCounts.OrderByDescending(c => c.Value).First().Key
                : "N/A";

            // Projected thefts calculation for next year removed per user request.

            sb.AppendLine($"| {location,-22} | {firstState,-10} | {stats.thefts,12} | {mostStolenKey,-22} | {percentRecovered,11:N1}% |");
        }

        sb.AppendLine("\n## Per-Location Vehicle Details (sampled, max 10 per location):\n");
        sb.AppendLine("| Location | State | VIN | Make | Model | Year | Color | Recovered |");
        sb.AppendLine("|----------|-------|-----|------|-------|------|-------|-----------|");
        foreach (var (location, stats) in topLocations)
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

        // Build HTML report
        var sbHtml = new StringBuilder();
        sbHtml.AppendLine("<!doctype html>");
        sbHtml.AppendLine("<html><head><meta charset=\"utf-8\"><title>Vehicle Theft and Recovery Statistics Report</title>");
        sbHtml.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#222}h1{margin-top:0}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ddd;padding:8px}th{background:#f7f7f7;position:sticky;top:0;z-index:1}tr:nth-child(even){background:#fafafa}.note{color:#666;font-size:.9em}</style>");
        sbHtml.AppendLine("</head><body>");
        sbHtml.AppendLine($"<h1>Vehicle Theft and Recovery Statistics Report</h1>");
        sbHtml.AppendLine($"<p class=\"note\">Generated on {DateTime.Now}</p>");

        // Summary table
        sbHtml.AppendLine("<h2>Top Locations</h2>");
        sbHtml.AppendLine("<table><thead><tr><th>Location</th><th>State</th><th>Total Thefts</th><th>Most Stolen Make/Model</th><th>Recovery Rate</th></tr></thead><tbody>");
        foreach (var (location, stats) in topLocations)
        {
            var percentRecovered = stats.thefts > 0 ? (stats.recoveries * 100.0 / stats.thefts) : 0;
            var firstState = stats.Item4.FirstOrDefault().state ?? "";
            var mostStolenKey = stats.carModelCounts.Count > 0
                ? stats.carModelCounts.OrderByDescending(c => c.Value).First().Key
                : "N/A";
            sbHtml.Append("<tr>")
                  .Append($"<td>{WebUtility.HtmlEncode(location)}</td>")
                  .Append($"<td>{WebUtility.HtmlEncode(firstState)}</td>")
                  .Append($"<td>{stats.thefts}</td>")
                  .Append($"<td>{WebUtility.HtmlEncode(mostStolenKey)}</td>")
                  .Append($"<td>{percentRecovered:N1}%</td>")
                  .Append("</tr>");
        }
        sbHtml.AppendLine("</tbody></table>");

        // Details table (sampled)
        sbHtml.AppendLine("<h2>Per-Location Vehicle Details (sampled, max 10 per location)</h2>");
        sbHtml.AppendLine("<table><thead><tr><th>Location</th><th>State</th><th>VIN</th><th>Make</th><th>Model</th><th>Year</th><th>Color</th><th>Recovered</th></tr></thead><tbody>");
        foreach (var (location, stats) in topLocations)
        {
            foreach (var detail in stats.Item4.Take(10))
            {
                sbHtml.Append("<tr>")
                      .Append($"<td>{WebUtility.HtmlEncode(location)}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.state ?? "")}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.vin ?? "")}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.make ?? "")}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.model ?? "")}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.year ?? "")}</td>")
                      .Append($"<td>{WebUtility.HtmlEncode(detail.color ?? "")}</td>")
                      .Append($"<td>{(detail.recovered ? "Yes" : "No")}</td>")
                      .Append("</tr>");
            }
        }
        sbHtml.AppendLine("</tbody></table>");
        sbHtml.AppendLine("</body></html>");

        // Build Excel report
        using var wb = new XLWorkbook();
        var wsSummary = wb.Worksheets.Add("Summary");
        int row = 1;
        wsSummary.Cell(row, 1).Value = "Location";
        wsSummary.Cell(row, 2).Value = "State";
        wsSummary.Cell(row, 3).Value = "Total Thefts";
        wsSummary.Cell(row, 4).Value = "Most Stolen Make/Model";
        wsSummary.Cell(row, 5).Value = "Recovery Rate";
        wsSummary.Range(row, 1, row, 5).Style.Font.Bold = true;
        row++;
        foreach (var (location, stats) in topLocations)
        {
            var fracRecovered = stats.thefts > 0 ? (stats.recoveries / (double)stats.thefts) : 0.0;
            var firstState = stats.Item4.FirstOrDefault().state ?? "";
            var mostStolenKey = stats.carModelCounts.Count > 0
                ? stats.carModelCounts.OrderByDescending(c => c.Value).First().Key
                : "N/A";
            wsSummary.Cell(row, 1).Value = location;
            wsSummary.Cell(row, 2).Value = firstState;
            wsSummary.Cell(row, 3).Value = stats.thefts;
            wsSummary.Cell(row, 4).Value = mostStolenKey;
            wsSummary.Cell(row, 5).Value = fracRecovered;
            wsSummary.Cell(row, 5).Style.NumberFormat.Format = "0.0%";
            row++;
        }
        wsSummary.Columns().AdjustToContents();
        wsSummary.SheetView.FreezeRows(1);
        var summaryUsed = wsSummary.RangeUsed();
        if (summaryUsed is not null)
        {
            summaryUsed.SetAutoFilter();
        }

        var wsDetails = wb.Worksheets.Add("Details");
        int drow = 1;
        wsDetails.Cell(drow, 1).Value = "Location";
        wsDetails.Cell(drow, 2).Value = "State";
        wsDetails.Cell(drow, 3).Value = "VIN";
        wsDetails.Cell(drow, 4).Value = "Make";
        wsDetails.Cell(drow, 5).Value = "Model";
        wsDetails.Cell(drow, 6).Value = "Year";
        wsDetails.Cell(drow, 7).Value = "Color";
        wsDetails.Cell(drow, 8).Value = "Recovered";
        wsDetails.Range(drow, 1, drow, 8).Style.Font.Bold = true;
        drow++;
        foreach (var (location, stats) in topLocations)
        {
            foreach (var detail in stats.Item4.Take(10))
            {
                wsDetails.Cell(drow, 1).Value = location;
                wsDetails.Cell(drow, 2).Value = detail.state ?? "";
                wsDetails.Cell(drow, 3).Value = detail.vin ?? "";
                wsDetails.Cell(drow, 4).Value = detail.make ?? "";
                wsDetails.Cell(drow, 5).Value = detail.model ?? "";
                wsDetails.Cell(drow, 6).Value = detail.year ?? "";
                wsDetails.Cell(drow, 7).Value = detail.color ?? "";
                wsDetails.Cell(drow, 8).Value = detail.recovered ? "Yes" : "No";
                drow++;
            }
        }
        wsDetails.Columns().AdjustToContents();
        wsDetails.SheetView.FreezeRows(1);
        var detailsUsed = wsDetails.RangeUsed();
        if (detailsUsed is not null)
        {
            detailsUsed.SetAutoFilter();
        }

        // Write reports to files in a 'reports' subdirectory under the current working directory.
        // Ensure the directory exists.
        var cwd = Directory.GetCurrentDirectory();
        var reportsDir = Path.Combine(cwd, "reports");
        Directory.CreateDirectory(reportsDir);

        var mdPath = Path.Combine(reportsDir, "TheftRecoveryReport.md");
        File.WriteAllText(mdPath, sb.ToString());

        var htmlPath = Path.Combine(reportsDir, "TheftRecoveryReport.html");
        File.WriteAllText(htmlPath, sbHtml.ToString());

        var xlsxPath = Path.Combine(reportsDir, "TheftRecoveryReport.xlsx");
        wb.SaveAs(xlsxPath);

        // Print report locations
        Console.WriteLine("Reports have been generated:");
        Console.WriteLine($"  - {mdPath}");
        Console.WriteLine($"  - {htmlPath}");
        Console.WriteLine($"  - {xlsxPath}");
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
    /// </summary>
    private static async Task<List<SearchDocument>> CreateSummaryDocumentsAsync(JsonElement jsonData, AppSettings settings)
    {
        var summaryDocs = new List<SearchDocument>();
        
        // Aggregate statistics
        var makeModelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var locationCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var yearCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var colorCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalVehicles = 0;
        int recoveredCount = 0;
        
        if (jsonData.ValueKind == JsonValueKind.Array)
        {
            foreach (var record in jsonData.EnumerateArray())
            {
                totalVehicles++;
                
                // Extract values
                string? make = null, model = null, year = null, color = null;
                string? theftCity = null, theftState = null, recoveryDate = null;
                
                foreach (var property in record.EnumerateObject())
                {
                    string? value = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
                    
                    if (property.Name.Equals("Make", StringComparison.OrdinalIgnoreCase)) make = value;
                    else if (property.Name.Equals("Model", StringComparison.OrdinalIgnoreCase)) model = value;
                    else if (property.Name.Equals("Year", StringComparison.OrdinalIgnoreCase)) year = value;
                    else if (property.Name.Equals("Color", StringComparison.OrdinalIgnoreCase)) color = value;
                    else if (property.Name.Contains("Theft City", StringComparison.OrdinalIgnoreCase)) theftCity = value;
                    else if (property.Name.Contains("Theft State", StringComparison.OrdinalIgnoreCase)) theftState = value;
                    else if (property.Name.Contains("Recovery Date", StringComparison.OrdinalIgnoreCase)) recoveryDate = value;
                }
                
                // Count make/model
                if (!string.IsNullOrWhiteSpace(make) && !string.IsNullOrWhiteSpace(model))
                {
                    string makeModel = $"{make} {model}";
                    makeModelCounts[makeModel] = makeModelCounts.GetValueOrDefault(makeModel, 0) + 1;
                }
                
                // Count location
                string location = !string.IsNullOrWhiteSpace(theftCity) ? $"{theftCity}, {theftState}" : theftState ?? "Unknown";
                if (!string.IsNullOrWhiteSpace(location))
                {
                    locationCounts[location] = locationCounts.GetValueOrDefault(location, 0) + 1;
                }
                
                // Count year
                if (!string.IsNullOrWhiteSpace(year))
                {
                    yearCounts[year] = yearCounts.GetValueOrDefault(year, 0) + 1;
                }
                
                // Count color
                if (!string.IsNullOrWhiteSpace(color))
                {
                    colorCounts[color] = colorCounts.GetValueOrDefault(color, 0) + 1;
                }
                
                // Count recovered
                if (!string.IsNullOrWhiteSpace(recoveryDate))
                {
                    recoveredCount++;
                }
            }
        }
        
        // Create summary document for most stolen vehicles
        var topMakeModels = makeModelCounts.OrderByDescending(x => x.Value).Take(20).ToList();
        var makeModelSummary = new StringBuilder();
        makeModelSummary.AppendLine("Vehicle Theft Statistics Summary - Most Commonly Stolen Vehicles:\n");
        makeModelSummary.AppendLine("This document contains comprehensive statistics about the most frequently stolen vehicle makes and models.");
        makeModelSummary.AppendLine($"\nTotal vehicles in database: {totalVehicles:N0}");
        makeModelSummary.AppendLine($"Total vehicles recovered: {recoveredCount:N0} ({(recoveredCount * 100.0 / Math.Max(totalVehicles, 1)):F1}%)\n");
        makeModelSummary.AppendLine("Top 20 Most Commonly Stolen Vehicle Makes and Models:\n");
        
        int rank = 1;
        foreach (var (makeModel, count) in topMakeModels)
        {
            double percentage = (count * 100.0) / Math.Max(totalVehicles, 1);
            makeModelSummary.AppendLine($"{rank}. {makeModel}: {count:N0} thefts ({percentage:F2}% of all thefts)");
            rank++;
        }
        
        summaryDocs.Add(new SearchDocument
        {
            ["id"] = "summary-most-stolen-vehicles",
            ["content"] = makeModelSummary.ToString(),
            ["source"] = "Aggregated Statistics",
            ["groupIndex"] = -1,
            ["rowStart"] = 0,
            ["rowEnd"] = totalVehicles,
            ["documentRowCount"] = totalVehicles,
            ["rowNumber"] = 0,
            ["rows_json"] = "{}"  // Empty JSON for summary docs
        });
        
        // Create summary document for locations
        var topLocations = locationCounts.OrderByDescending(x => x.Value).Take(20).ToList();
        var locationSummary = new StringBuilder();
        locationSummary.AppendLine("Vehicle Theft Statistics Summary - Theft Locations:\n");
        locationSummary.AppendLine("This document contains statistics about where vehicles are most commonly stolen.");
        locationSummary.AppendLine($"\nTotal theft locations tracked: {locationCounts.Count:N0}\n");
        locationSummary.AppendLine("Top 20 Vehicle Theft Locations:\n");
        
        rank = 1;
        foreach (var (location, count) in topLocations)
        {
            double percentage = (count * 100.0) / Math.Max(totalVehicles, 1);
            locationSummary.AppendLine($"{rank}. {location}: {count:N0} thefts ({percentage:F2}% of all thefts)");
            rank++;
        }
        
        summaryDocs.Add(new SearchDocument
        {
            ["id"] = "summary-theft-locations",
            ["content"] = locationSummary.ToString(),
            ["source"] = "Aggregated Statistics",
            ["groupIndex"] = -2,
            ["rowStart"] = 0,
            ["rowEnd"] = totalVehicles,
            ["documentRowCount"] = totalVehicles,
            ["rowNumber"] = 0,
            ["rows_json"] = "{}"  // Empty JSON for summary docs
        });
        
        // Create summary document for vehicle years
        var topYears = yearCounts.OrderByDescending(x => x.Value).Take(20).ToList();
        var yearSummary = new StringBuilder();
        yearSummary.AppendLine("Vehicle Theft Statistics Summary - Vehicle Years:\n");
        yearSummary.AppendLine("This document contains statistics about which model years are most commonly stolen.");
        yearSummary.AppendLine("\nMost Commonly Stolen Vehicle Years:\n");
        
        foreach (var (year, count) in topYears)
        {
            double percentage = (count * 100.0) / Math.Max(totalVehicles, 1);
            yearSummary.AppendLine($"Year {year}: {count:N0} thefts ({percentage:F2}% of all thefts)");
        }
        
        summaryDocs.Add(new SearchDocument
        {
            ["id"] = "summary-vehicle-years",
            ["content"] = yearSummary.ToString(),
            ["source"] = "Aggregated Statistics",
            ["groupIndex"] = -3,
            ["rowStart"] = 0,
            ["rowEnd"] = totalVehicles,
            ["documentRowCount"] = totalVehicles,
            ["rowNumber"] = 0,
            ["rows_json"] = "{}"  // Empty JSON for summary docs
        });
        
        return summaryDocs;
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
