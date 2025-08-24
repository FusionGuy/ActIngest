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
    /// Maximum allowed characters per row for embedding request (safety cap).
    /// </summary>
    public int MaxContentChars { get; private set; } = 12000; // crude safety cap for embedding input

    /// <summary>
    /// Loads AppSettings from environment variables,
    /// throwing error on missing required values, provides defaults for optional.
    /// </summary>
    /// <returns>Populated AppSettings object</returns>
    public static AppSettings FromEnvironment()
    {
        var s = new AppSettings
        {
            AzureOpenAiEndpoint = GetRequired("AZURE_OPENAI_ENDPOINT"),
            AzureOpenAiApiKey = GetRequired("AZURE_OPENAI_API_KEY"),
            EmbeddingDeployment = GetRequired("AZURE_OPENAI_EMBEDDINGS_DEPLOYMENT"),
            AzureSearchEndpoint = GetRequired("AZURE_SEARCH_ENDPOINT"),
            AzureSearchAdminKey = GetRequired("AZURE_SEARCH_ADMIN_KEY"),
            IndexName = GetOptional("AZURE_SEARCH_INDEX", "autotheft-index"),
            CsvPath = GetOptional("CSV_PATH", "marc_exportcsv.csv"),
            BatchSize = int.TryParse(Environment.GetEnvironmentVariable("BATCH_SIZE"), out var bs) && bs > 0 ? bs : 16,
            MaxContentChars = int.TryParse(Environment.GetEnvironmentVariable("MAX_CONTENT_CHARS"), out var mc) && mc > 0 ? mc : 12000,
            MaxRows = int.TryParse(Environment.GetEnvironmentVariable("MAX_ROWS"), out var mr) && mr > 0 ? mr : null,
            AzureOpenAiApiVersion = GetOptional("AZURE_OPENAI_API_VERSION", "2024-06-01")
        };

        // Validate existence of required CSV source file.
        if (!File.Exists(s.CsvPath))
        {
            throw new FileNotFoundException($"CSV_PATH '{s.CsvPath}' does not exist.");
        }
        return s;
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
        if (MaxRows.HasValue) Console.WriteLine($"  MAX_ROWS                 = {MaxRows}");
    }

    /// <summary>
    /// Gets a required environment variable, throwing error if missing/empty.
    /// </summary>
    /// <param name="name">Environment variable name</param>
    /// <returns>Value of environment variable</returns>
    private static string GetRequired(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Missing required environment variable: {name}");
        }
        return value;
    }

    /// <summary>
    /// Gets an optional environment variable, returning fallback if missing.
    /// </summary>
    /// <param name="name">Environment variable name</param>
    /// <param name="fallback">Fallback value if not present</param>
    /// <returns>Value or fallback</returns>
    private static string GetOptional(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }
}
