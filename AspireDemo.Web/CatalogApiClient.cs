namespace AspireDemo.Web;

/// <summary>A book, as returned by the catalog API.</summary>
public record Book(int Id, string Title, string Author, int Year, decimal Price, string Genre);

/// <summary>
/// Typed client for the catalog API.
/// </summary>
/// <remarks>
/// The interesting thing about this class is how ordinary it is. There is no service
/// discovery code, no retry logic, and no base address -- all three were configured once
/// in Program.cs and ServiceDefaults, so the client is left to express only the API shape.
///
/// The injected <see cref="HttpClient"/> already carries a resolver that turns
/// "https+http://catalog" into a real address, and a resilience pipeline that retries
/// transient failures and trips a circuit breaker on sustained ones.
/// </remarks>
/// <param name="httpClient">Configured by AddHttpClient in Program.cs.</param>
public class CatalogApiClient(HttpClient httpClient)
{
    /// <summary>Fetches books from the catalog API.</summary>
    /// <param name="maxItems">Upper bound on how many records to materialise.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<Book[]> GetBooksAsync(int maxItems = 20, CancellationToken cancellationToken = default)
    {
        List<Book>? books = null;

        // Streaming deserialisation: records are yielded as they arrive rather than after
        // the whole response is buffered. Note the relative path -- the base address came
        // from service discovery.
        await foreach (var book in httpClient
            .GetFromJsonAsAsyncEnumerable<Book>("/books", cancellationToken))
        {
            if (books?.Count >= maxItems)
            {
                break;
            }

            if (book is not null)
            {
                books ??= [];
                books.Add(book);
            }
        }

        return books?.ToArray() ?? [];
    }
}
