import os
from azure.search.documents import SearchClient
from azure.core.credentials import AzureKeyCredential

# Load settings
endpoint = os.environ.get("AZURE_SEARCH_ENDPOINT")
key = os.environ.get("AZURE_SEARCH_ADMIN_KEY")
index_name = os.environ.get("INDEX_NAME", "vehicle-theft-index")

# Create client
search_client = SearchClient(endpoint, index_name, AzureKeyCredential(key))

# Search for summary documents
print("Searching for summary documents...")
results = search_client.search(
    search_text="most commonly stolen vehicles statistics summary",
    select=["id", "content", "groupIndex"],
    top=5
)

print("\nResults found:")
for result in results:
    print(f"ID: {result['id']}")
    print(f"Group Index: {result.get('groupIndex', 'N/A')}")
    print(f"Content preview: {result['content'][:200] if 'content' in result else 'No content'}...")
    print("-" * 50)

# Also try to get a specific summary doc by ID
print("\nTrying to fetch summary document directly by ID...")
try:
    doc = search_client.get_document(key="summary-most-stolen-vehicles")
    print(f"Found document: {doc['id']}")
    print(f"Content preview: {doc['content'][:500] if 'content' in doc else 'No content'}...")
except Exception as e:
    print(f"Error fetching document: {e}")
