// ============================================================================
// Copyright 2025 Planet Technologies, Inc.
// Author: Marc Merritt (mmerritt@goplanet.com)
// File: TestSearch.cs
// Description: Example search queries against Azure AI Search index used by ingestion.
// License: All rights reserved.
// ============================================================================

using System;
using System.Linq;
using System.Threading.Tasks;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;

namespace ActIngest
{
    class TestSearch
    {
        // Renamed test entrypoint to prevent clash with main program entrypoint.
        // Demonstrates typical usage of the Azure SearchClient for keyword queries,
        // selection of limited fields, and pagination via Size.
        public static async Task TestSearchMain(string[] args)
        {
            var endpoint = Environment.GetEnvironmentVariable("AZURE_SEARCH_ENDPOINT");
            var key = Environment.GetEnvironmentVariable("AZURE_SEARCH_ADMIN_KEY");
            var indexName = Environment.GetEnvironmentVariable("INDEX_NAME") ?? "vehicle-theft-index";
    
            if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(key))
            {
                Console.WriteLine("Please set AZURE_SEARCH_ENDPOINT and AZURE_SEARCH_ADMIN_KEY environment variables");
                return;
            }
    
            // Construct a client capable of issuing both full-text and vector-enabled searches,
            // depending on index configuration. Here we use keyword search with field selection.
            var searchClient = new SearchClient(new Uri(endpoint), indexName, new AzureKeyCredential(key));
    
            Console.WriteLine("Searching for 'most commonly stolen vehicles'...");
            var searchOptions = new SearchOptions
            {
                Select = { "id", "content", "groupIndex" },
                Size = 5
            };
    
            var searchResponse = await searchClient.SearchAsync<SearchDocument>("most commonly stolen vehicles", searchOptions);
            
            Console.WriteLine("\nSearch Results:");
            Console.WriteLine($"Total matches: {searchResponse.Value.TotalCount ?? 0}");
            
            await foreach (var result in searchResponse.Value.GetResultsAsync())
            {
                var doc = result.Document;
                Console.WriteLine($"\nID: {doc["id"]}");
                if (doc.ContainsKey("groupIndex"))
                    Console.WriteLine($"Group Index: {doc["groupIndex"]}");
                
                var content = doc["content"]?.ToString() ?? "No content";
                if (content.Length > 300)
                    content = content.Substring(0, 300) + "...";
                Console.WriteLine($"Content: {content}");
                Console.WriteLine(new string('-', 50));
            }

            // Try searching more specifically
            Console.WriteLine("\n\nSearching for 'Vehicle Theft Statistics Summary'...");
            searchResponse = await searchClient.SearchAsync<SearchDocument>("Vehicle Theft Statistics Summary", searchOptions);
            
            Console.WriteLine($"Total matches: {searchResponse.Value.TotalCount ?? 0}");
            
            await foreach (var result in searchResponse.Value.GetResultsAsync())
            {
                var doc = result.Document;
                Console.WriteLine($"\nID: {doc["id"]}");
                var content = doc["content"]?.ToString() ?? "No content";
                if (content.Length > 300)
                    content = content.Substring(0, 300) + "...";
                Console.WriteLine($"Content: {content}");
            }

            // Try to fetch summary document directly by ID
            Console.WriteLine("\n\nFetching summary document directly by ID...");
            try
            {
                var docResponse = await searchClient.GetDocumentAsync<SearchDocument>("summary-most-stolen-vehicles");
                if (docResponse.Value != null)
                {
                    Console.WriteLine($"Found document: {docResponse.Value["id"]}");
                    var content = docResponse.Value["content"]?.ToString() ?? "No content";
                    if (content.Length > 500)
                        content = content.Substring(0, 500) + "...";
                    Console.WriteLine($"Content preview: {content}");
                }
            }
            catch (RequestFailedException e) when (e.Status == 404)
            {
                Console.WriteLine("Summary document 'summary-most-stolen-vehicles' not found in index!");
            }
            catch (Exception e)
            {
                Console.WriteLine($"Error fetching document: {e.Message}");
            }

            // Check total document count
            Console.WriteLine("\n\nChecking index statistics...");
            var countResponse = await searchClient.GetDocumentCountAsync();
            Console.WriteLine($"Total documents in index: {countResponse.Value}");
        }
    }
}
