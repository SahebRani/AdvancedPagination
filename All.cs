using System.Diagnostics;

using Microsoft.EntityFrameworkCore;

namespace AdvancedPagination.Api;

public record Post
{
    public long Id { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public record PagedResult<T>(List<T> Items, int TotalCount, int PageNumber, int PageSize) {
    public bool HasNextPage => (PageNumber * PageSize) < TotalCount;
    public bool HasPreviousPage => PageNumber > 1;
}

public record CursorResult<T>(List<T> Items, long? NextCursor);

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<Post> Posts { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // ایندکس کلیدی برای پرفورمنس Cursor Pagination
        modelBuilder.Entity<Post>().HasIndex(p => p.Id).IsDescending();

        // ایندکس ترکیبی حیاتی برای پرفورمنس Keyset Pagination
        //modelBuilder.Entity<Post>()
        //    .HasIndex(p => new { p.CreatedAt, p.Id })
        //    .IsDescending(true, true); // به ترتیب نزولی برای فید
    }
}

public class RequestTimingMiddleware(RequestDelegate next, ILogger<RequestTimingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await next(context);
        }
        finally
        {
            stopwatch.Stop();
            var elapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            logger.LogInformation(
                "Request [{Method}] at path [{Path}] took {ElapsedMilliseconds}ms to complete.",
                context.Request.Method,
                context.Request.Path,
                elapsedMilliseconds);
        }
    }
}