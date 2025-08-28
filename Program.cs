using AdvancedPagination.Api;

using Bogus;

using EFCoreSecondLevelCacheInterceptor;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

// ۱. فعال‌سازی کش سطح دوم EF Core
builder.Services.AddEFSecondLevelCache(options =>
    options.UseMemoryCacheProvider().ConfigureLogging(true)
);

// ۲. ثبت DbContext به همراه Interceptor کش
builder.Services.AddDbContextPool<ApplicationDbContext>((serviceProvider, options) =>
    options.UseSqlServer(connectionString)
           .AddInterceptors(serviceProvider.GetRequiredService<SecondLevelCacheInterceptor>())
);

// ۳. فعال‌سازی OutputCache
builder.Services.AddOutputCache(options =>
{
    // تعریف یک "پالیسی" برای کش کردن داده‌های صفحه‌بندی شده
    options.AddPolicy("PagedDataPolicy", p => p
        .Expire(TimeSpan.FromSeconds(60)) // کش به مدت ۶۰ ثانیه
        .SetVaryByQuery("pageNumber", "pageSize")); // کلید کش بر اساس این پارامترها ساخته شود
});

// ۴. فعال‌سازی HybridCache
builder.Services.AddHybridCache();
// برای استفاده در محیط واقعی، می‌توانید یک بک‌اند توزیع‌شده هم اضافه کنید
// .WithRedis(builder.Configuration.GetConnectionString("Redis"));

// Define a specific CORS policy
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(
        policy =>
        {
            // The URL of your Next.js app
            policy.WithOrigins("http://localhost:3000")
                  .AllowAnyHeader()
                  .AllowAnyMethod();
        });
});

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// Apply the CORS middleware
app.UseCors();

app.UseOutputCache(); // فعال‌سازی میان‌افزار OutputCache

app.UseMiddleware<RequestTimingMiddleware>();

var ctx = CancellationToken.None;

// Seed کردن داده‌ها (فقط یک بار در اولین اجرا)
await SeedDatabaseAsync(app, ctx);

app.MapGet("/api/posts/offset-normal", async (ApplicationDbContext context, int pageNumber = 1, int pageSize = 10) =>
{
    var totalCount = await context.Posts.CountAsync();
    var posts = await context.Posts.OrderByDescending(p => p.Id)
        .Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();
    return Results.Ok(new PagedResult<Post>(posts, totalCount, pageNumber, pageSize));
})
    .WithTags("Offset Pagination");

app.MapGet("/api/posts/offset-count-cached", async (ApplicationDbContext context, int pageNumber = 1, int pageSize = 10) =>
{
    var totalCount = await context.Posts.Cacheable(CacheExpirationMode.Absolute, TimeSpan.FromMinutes(5)).CountAsync();
    var posts = await context.Posts.OrderByDescending(p => p.Id).Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();
    return Results.Ok(new PagedResult<Post>(posts, totalCount, pageNumber, pageSize));
})
    .WithTags("Offset Pagination");

app.MapGet("/api/posts/offset-output-cached", async (ApplicationDbContext context, int pageNumber = 1, int pageSize = 10) =>
{
    var totalCount = await context.Posts.CountAsync();
    var posts = await context.Posts.OrderByDescending(p => p.Id).Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();
    return Results.Ok(new PagedResult<Post>(posts, totalCount, pageNumber, pageSize));
})
    .CacheOutput("PagedDataPolicy").WithTags("Offset Pagination");

app.MapGet("/api/posts/offset-hybrid-cached", async (ApplicationDbContext context, HybridCache cache, int pageNumber = 1, int pageSize = 10) =>
{
    // ۱. ساخت یک کلید یکتا برای کش بر اساس پارامترهای ورودی
    var cacheKey = $"posts_p{pageNumber}_ps{pageSize}";
    // ۲. استفاده از GetOrCreateAsync
    // این متد ابتدا در کش به دنبال کلید می‌گردد.
    // اگر پیدا نکرد، تابع (factory) داخل آن را اجرا کرده و نتیجه را کش می‌کند. 
    var result = await cache.GetOrCreateAsync(cacheKey, async token =>
    {
        Console.WriteLine($"--- Cache miss for key: {cacheKey}. Fetching from DB... ---");

        // این کد دقیقاً همان منطق حالت نرمال (قدم اول) است
        // و فقط زمانی اجرا می‌شود که داده در کش نباشد.
        var totalCount = await context.Posts.CountAsync(token);
        var posts = await context.Posts.OrderByDescending(p => p.Id).Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(token);
        return new PagedResult<Post>(posts, totalCount, pageNumber, pageSize);
    },
    // تنظیمات کش: کش به مدت ۶۰ ثانیه
    new HybridCacheEntryOptions { Expiration = TimeSpan.FromSeconds(30) });
    return Results.Ok(result);
})
    .WithTags("Offset Pagination");

app.MapGet("/api/posts/cursor", async (ApplicationDbContext context, long? cursor, int pageSize = 10) =>
{
    var query = context.Posts.AsQueryable();
    if (cursor.HasValue)
    {
        query = query.Where(p => p.Id < cursor.Value);
        //query = query.Where(p => p.CreatedAt < cursorDate || (p.CreatedAt == cursorDate && p.Id < cursorId));
    }

    var posts = await query.OrderByDescending(p => p.Id).Take(pageSize).ToListAsync();
    long? nextCursor = posts.Count != 0 ? posts.Last().Id : null;
    return Results.Ok(new CursorResult<Post>(posts, nextCursor));
})
    .WithTags("Cursor Pagination");

await app.RunAsync(ctx);

// متد برای تولید ۱ میلیون رکورد
static async Task SeedDatabaseAsync(IHost app, CancellationToken ctx = default)
{
    await using var scope = app.Services.CreateAsyncScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await dbContext.Database.EnsureCreatedAsync(ctx);
    if (!await dbContext.Posts.AnyAsync(ctx))
    {
        Console.WriteLine("Seeding database with 1 million posts...");
        var faker = new Faker<Post>()
            .RuleFor(p => p.Content, f => f.Lorem.Sentence())
            //.RuleFor(p => p.ImageUrl, f => f.Image.PicsumUrl())
            .RuleFor(p => p.ImageUrl, f => f.Image.PicsumUrl(640, 480))
            //.RuleFor(p => p.ImageUrl, f => f.Image.LoremFlickrUrl(640, 480, "nature,city,people"))
            .RuleFor(p => p.CreatedAt, f => f.Date.Past(3))
        ;

        const int batchSize = 1000;
        for (int i = 0; i < 1_000_000 / batchSize; i++)
        {
            var posts = faker.Generate(batchSize);
            await dbContext.Posts.AddRangeAsync(posts, ctx);
            await dbContext.SaveChangesAsync(ctx);
            Console.WriteLine($"Batch {i + 1} of 1000 inserted.");
        }
        Console.WriteLine("Seeding complete!");
    }
}