using Microsoft.Extensions.Configuration;

namespace ActIngest;

/// <summary>
/// Holds all configuration/environment variables required for ingestion.
/// Provides factory method to load from environment and validation.
/// </summary>
internal sealed class AppSettings
{
    /// <summary>
    /// The endpoint URI for Azure OpenAI Service.
    /// </summary>
    public string AzureOpenAiEndpoint { get; private set; } = string.Empty;
    /// <summary>
    /// The API key for Azure OpenAI authentication.
    /// </summary>
    public string AzureOpenAiApiKey { get; private set; } = string.Empty;
    /// <summary>
    /// The deployment name for embeddings.
    /// </summary>
    public string EmbeddingDeployment { get; private set; } = string.Empty;
    /// <summary>
    /// The API version for Azure OpenAI REST calls.
    /// </summary>
    public string AzureOpenAiApiVersion { get; private set; } = "2024-06-01";

    /// <summary>
    /// Endpoint URI for Azure AI Search instance.
    /// </summary>
    public string AzureSearchEndpoint { get; private set; } = string.Empty;
    /// <summary>
    /// Admin API key for Azure AI Search.
    /// </summary>
    public string AzureSearchAdminKey { get; private set; } = string.Empty;
    /// <summary>
    /// Name of index to target for ingestion.
    /// </summary>
    public string IndexName { get; private set; } = "autotheft-index";

    /// <summary>
    /// Path to source CSV for ingestion.
    /// </summary>
    public string CsvPath { get; private set; } = "marc_exportcsv.csv";

    /// <summary>
    /// Number of rows to batch per embedding/upload API call.
    /// </summary>
    public int BatchSize { get; private set; } = 16;
    /// <summary>
    /// Optional max row limit for partial ingest (null = all).
    /// </summary>
    public int? MaxRows { get; private set; }
    /// <summary>
    /// Maximum allowed characters per document content used for embedding (safety cap).
    /// </summary>
    public int MaxContentChars { get; private set; } = 12000; // crude safety cap for embedding input
    /// <summary>
    /// Number of CSV rows to aggregate into a single Azure Search document.
    /// </summary>
    public int RowsPerDocument { get; private set; } = 1000;

    /// <summary>
    /// Loads AppSettings from environment variables,
    /// throwing error on missing required values, provides defaults for optional.
    /// </summary>
    /// <returns>Populated AppSettings object</returns>
public static AppSettings FromEnvironment()
{
    // Load configuration from optional JSON files and environment variables.
    var cfg = new ConfigurationBuilder()
        .SetBasePath(Directory.GetCurrentDirectory())
        .AddJsonFile("appsettings.json", optional: true)
        .AddJsonFile("appsettings.local.json", optional: true)
        .AddEnvironmentVariables()
        .Build();

    var s = new AppSettings
    {
        AzureOpenAiEndpoint = GetRequired(cfg, "AZURE_OPENAI_ENDPOINT", "AzureOpenAI:Endpoint"),
        AzureOpenAiApiKey = GetRequired(cfg, "AZURE_OPENAI_API_KEY", "AzureOpenAI:ApiKey"),
        EmbeddingDeployment = GetRequired(cfg, "AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT", "AzureOpenAI:EmbeddingsDeployment"),
        AzureSearchEndpoint = GetRequired(cfg, "AZURE_SEARCH_ENDPOINT", "AzureSearch:Endpoint"),
        AzureSearchAdminKey = GetRequired(cfg, "AZURE_SEARCH_ADMIN_KEY", "AzureSearch:AdminKey"),
        IndexName = GetOptional(cfg, "AZURE_SEARCH_INDEX", "autotheft-index", "AzureSearch:IndexName"),
        CsvPath = GetOptional(cfg, "CSV_PATH", "marc_exportcsv.csv", "Ingest:CsvPath"),
        BatchSize = int.TryParse(GetOptional(cfg, "BATCH_SIZE", string.Empty, "Ingest:BatchSize"), out var bs) && bs > 0 ? bs : 16,
        MaxContentChars = int.TryParse(GetOptional(cfg, "MAX_CONTENT_CHARS", string.Empty, "Ingest:MaxContentChars"), out var mc) && mc > 0 ? mc : 12000,
        MaxRows = int.TryParse(GetOptional(cfg, "MAX_ROWS", string.Empty, "Ingest:MaxRows"), out var mr) && mr > 0 ? mr : null,
        AzureOpenAiApiVersion = GetOptional(cfg, "AZURE_OPENAI_API_VERSION", "2024-06-01", "AzureOpenAI:ApiVersion"),
        RowsPerDocument = int.TryParse(GetOptional(cfg, "ROWS_PER_DOCUMENT", string.Empty, "Ingest:RowsPerDocument"), out var rpd) && rpd > 0 ? rpd : 500
    };

    // Defer CSV existence validation until after any command-line overrides are applied.
    return s;
}

    /// <summary>
    /// Apply command-line overrides for selected ingestion parameters. Any null values are ignored.
    /// </summary>
    /// <param name="csvPath">Optional CSV path to override</param>
    /// <param name="batchSize">Optional batch size (>0)</param>
    /// <param name="rowsPerDocument">Optional rows per document (>0)</param>
    /// <param name="maxRows">Optional max rows (<=0 or null means no limit)</param>
    public void ApplyOverrides(string? csvPath, int? batchSize, int? rowsPerDocument, int? maxRows)
    {
        if (!string.IsNullOrWhiteSpace(csvPath))
        {
            CsvPath = csvPath!;
        }
        if (batchSize.HasValue)
        {
            if (batchSize.Value <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be > 0.");
            BatchSize = batchSize.Value;
        }
        if (rowsPerDocument.HasValue)
        {
            if (rowsPerDocument.Value <= 0) throw new ArgumentOutOfRangeException(nameof(rowsPerDocument), "Rows per document must be > 0.");
            RowsPerDocument = rowsPerDocument.Value;
        }
        if (maxRows.HasValue)
        {
            MaxRows = maxRows.Value > 0 ? maxRows.Value : null;
        }
    }

    /// <summary>
    /// Prints a summary of loaded configuration to the console.
    /// </summary>
public void PrintSummary()
{
    Console.WriteLine("Configuration:");
    Console.WriteLine($"  CSV_PATH                 = {CsvPath}");
    Console.WriteLine($"  AZURE_SEARCH_ENDPOINT    = {AzureSearchEndpoint}");
    Console.WriteLine($"  AZURE_SEARCH_INDEX       = {IndexName}");
    Console.WriteLine($"  AZURE_OPENAI_ENDPOINT    = {AzureOpenAiEndpoint}");
    Console.WriteLine($"  EMBEDDINGS_DEPLOYMENT    = {EmbeddingDeployment}");
    Console.WriteLine($"  OPENAI_API_VERSION       = {AzureOpenAiApiVersion}");
    Console.WriteLine($"  BATCH_SIZE               = {BatchSize}");
    Console.WriteLine($"  ROWS_PER_DOCUMENT        = {RowsPerDocument}");
    if (MaxRows.HasValue) Console.WriteLine($"  MAX_ROWS                 = {MaxRows}");
}

    /// <summary>
    /// Gets a required environment variable, throwing error if missing/empty.
    /// </summary>
    /// <param name="name">Environment variable name</param>
    /// <returns>Value of environment variable</returns>
    private static string GetRequired(IConfiguration cfg, string envName, string? jsonKey = null)
    {
        var value = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(value)) return value;
        if (!string.IsNullOrWhiteSpace(jsonKey))
        {
            var jv = cfg[jsonKey];
            if (!string.IsNullOrWhiteSpace(jv)) return jv;
        }
        // Also check flat key in JSON
        var flat = cfg[envName];
        if (!string.IsNullOrWhiteSpace(flat)) return flat;
        throw new InvalidOperationException($"Missing required environment variable: {envName}");
    }

    /// <summary>
    /// Gets an optional environment/config variable, returning fallback if missing.
    /// </summary>
    private static string GetOptional(IConfiguration cfg, string envName, string fallback, string? jsonKey = null)
    {
        var value = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(value)) return value;
        if (!string.IsNullOrWhiteSpace(jsonKey))
        {
            var jv = cfg[jsonKey];
            if (!string.IsNullOrWhiteSpace(jv)) return jv;
        }
        var flat = cfg[envName];
        return string.IsNullOrWhiteSpace(flat) ? fallback : flat;
    }
}

public class SemanticField
{
    public string FieldName { get; set; }
    public SemanticField(string fieldName)
    {
        FieldName = fieldName;
    }
}

public class PrioritizedFields
{
    public SemanticField? TitleField { get; set; }
    public List<SemanticField> ContentFields { get; } = new List<SemanticField>();
}
