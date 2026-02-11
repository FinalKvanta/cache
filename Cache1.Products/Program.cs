using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;

const int requestsCount = 700;
var ttl = TimeSpan.FromSeconds(2);
var workload = WorkloadBuilder.BuildProductIds(requestsCount, seed: 42);

Console.WriteLine("=== Задание «Кэш 1»: Продукты ===");
Console.WriteLine($"Всего запросов: {workload.Count}");
Console.WriteLine();

var noCache = await ProductBenchmark.RunWithoutCacheAsync(workload);
var withCache = await ProductBenchmark.RunWithCacheAsync(workload, ttl);

Console.WriteLine("1) Анализ (профилирование без кэша)");
ProductBenchmark.PrintProfiler(noCache.ProfilerSnapshot);
Console.WriteLine();

Console.WriteLine("2) Реализация");
Console.WriteLine($"Кэш: MemoryCache, TTL (AbsoluteExpirationRelativeToNow) = {ttl.TotalSeconds:0.#} сек.");
Console.WriteLine();

Console.WriteLine("3) Сравнение производительности");
ProductBenchmark.PrintComparison(noCache, withCache);
Console.WriteLine();

Console.WriteLine("4) Проверка TTL");
Console.WriteLine($"DB-вызовов до ожидания TTL: {withCache.TtlProbeCallsBefore}");
Console.WriteLine($"DB-вызовов после ожидания TTL и повторного запроса: {withCache.TtlProbeCallsAfter}");
Console.WriteLine(
    withCache.TtlProbeCallsAfter == withCache.TtlProbeCallsBefore + 1
        ? "TTL подтвержден: запись протухла и перечиталась из БД."
        : "TTL не подтвердился в текущем запуске.");

sealed record Product(int Id, string Name, decimal Price);

interface IProductRepository
{
    Task<Product> GetByIdAsync(int productId, CancellationToken cancellationToken = default);
    int TotalCalls { get; }
    QueryProfiler Profiler { get; }
}

interface IProductQueryService
{
    Task<Product> GetByIdAsync(int productId, CancellationToken cancellationToken = default);
}

sealed class FakeProductRepository : IProductRepository
{
    private readonly IReadOnlyDictionary<int, Product> _products;

    public FakeProductRepository(IReadOnlyDictionary<int, Product> products)
    {
        _products = products;
    }

    public int TotalCalls { get; private set; }
    public QueryProfiler Profiler { get; } = new();

    public async Task<Product> GetByIdAsync(int productId, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        TotalCalls++;
        await Task.Delay(GetDelayMs(productId), cancellationToken);

        if (!_products.TryGetValue(productId, out var product))
        {
            throw new KeyNotFoundException($"Product with id={productId} not found.");
        }

        stopwatch.Stop();
        Profiler.AddSample($"product:{productId}", stopwatch.Elapsed.TotalMilliseconds);
        return product;
    }

    private static int GetDelayMs(int productId) =>
        productId switch
        {
            <= 3 => 14,
            <= 10 => 8,
            <= 25 => 5,
            _ => 3
        };
}

sealed class DirectProductQueryService : IProductQueryService
{
    private readonly IProductRepository _repository;

    public DirectProductQueryService(IProductRepository repository)
    {
        _repository = repository;
    }

    public Task<Product> GetByIdAsync(int productId, CancellationToken cancellationToken = default) =>
        _repository.GetByIdAsync(productId, cancellationToken);
}

sealed class CachedProductQueryService : IProductQueryService, IDisposable
{
    private readonly IProductRepository _repository;
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _ttl;

    public CachedProductQueryService(IProductRepository repository, TimeSpan ttl)
    {
        _repository = repository;
        _ttl = ttl;
        _cache = new MemoryCache(new MemoryCacheOptions());
    }

    public int CacheHits { get; private set; }
    public int CacheMisses { get; private set; }

    public async Task<Product> GetByIdAsync(int productId, CancellationToken cancellationToken = default)
    {
        var key = $"product:{productId}";
        if (_cache.TryGetValue<Product>(key, out var cachedProduct))
        {
            CacheHits++;
            return cachedProduct!;
        }

        CacheMisses++;
        var product = await _repository.GetByIdAsync(productId, cancellationToken);
        _cache.Set(
            key,
            product,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = _ttl
            });
        return product;
    }

    public void Dispose() => (_cache as MemoryCache)?.Dispose();
}

static class ProductDataSource
{
    public static IReadOnlyDictionary<int, Product> CreateProducts()
    {
        var result = new Dictionary<int, Product>();
        for (var id = 1; id <= 50; id++)
        {
            result[id] = new Product(id, $"Product {id}", 100 + id * 3.5m);
        }

        return result;
    }
}

static class WorkloadBuilder
{
    public static IReadOnlyList<int> BuildProductIds(int count, int seed)
    {
        var random = new Random(seed);
        var ids = new List<int>(count);

        for (var i = 0; i < count; i++)
        {
            var bucket = random.Next(100);
            var productId =
                bucket < 55 ? random.Next(1, 4) :
                bucket < 80 ? random.Next(4, 11) :
                random.Next(11, 51);
            ids.Add(productId);
        }

        return ids;
    }
}

sealed record QueryStat(string Query, int Calls, double AverageMs, double MaxMs);

sealed class QueryProfiler
{
    private readonly Dictionary<string, QueryAggregate> _aggregates = new();

    public void AddSample(string query, double elapsedMs)
    {
        if (_aggregates.TryGetValue(query, out var aggregate))
        {
            _aggregates[query] = aggregate.With(elapsedMs);
            return;
        }

        _aggregates[query] = QueryAggregate.Create(elapsedMs);
    }

    public QueryProfilerSnapshot BuildSnapshot()
    {
        var allStats = _aggregates
            .Select(item => new QueryStat(item.Key, item.Value.Calls, item.Value.AverageMs, item.Value.MaxMs))
            .ToList();

        return new QueryProfilerSnapshot(
            allStats
                .OrderByDescending(x => x.Calls)
                .ThenByDescending(x => x.AverageMs)
                .Take(5)
                .ToList(),
            allStats
                .OrderByDescending(x => x.AverageMs)
                .ThenByDescending(x => x.Calls)
                .Take(5)
                .ToList());
    }

    private readonly record struct QueryAggregate(int Calls, double TotalMs, double MaxMs)
    {
        public double AverageMs => TotalMs / Calls;

        public QueryAggregate With(double sampleMs) =>
            new(Calls + 1, TotalMs + sampleMs, Math.Max(MaxMs, sampleMs));

        public static QueryAggregate Create(double sampleMs) =>
            new(1, sampleMs, sampleMs);
    }
}

sealed record QueryProfilerSnapshot(
    IReadOnlyList<QueryStat> TopByFrequency,
    IReadOnlyList<QueryStat> TopByAverageLatency);

sealed record ScenarioResult(
    string Name,
    int TotalRequests,
    TimeSpan TotalTime,
    double AverageLatencyMs,
    int DatabaseCalls,
    int CacheHits,
    int CacheMisses,
    QueryProfilerSnapshot ProfilerSnapshot,
    int TtlProbeCallsBefore = 0,
    int TtlProbeCallsAfter = 0);

static class ProductBenchmark
{
    public static async Task<ScenarioResult> RunWithoutCacheAsync(IReadOnlyList<int> workload)
    {
        var repository = new FakeProductRepository(ProductDataSource.CreateProducts());
        var service = new DirectProductQueryService(repository);

        var (totalTime, averageLatency) = await ExecuteWorkloadAsync(service, workload);
        return new ScenarioResult(
            Name: "Без кэша",
            TotalRequests: workload.Count,
            TotalTime: totalTime,
            AverageLatencyMs: averageLatency,
            DatabaseCalls: repository.TotalCalls,
            CacheHits: 0,
            CacheMisses: 0,
            ProfilerSnapshot: repository.Profiler.BuildSnapshot());
    }

    public static async Task<ScenarioResult> RunWithCacheAsync(IReadOnlyList<int> workload, TimeSpan ttl)
    {
        var repository = new FakeProductRepository(ProductDataSource.CreateProducts());
        using var service = new CachedProductQueryService(repository, ttl);

        var (totalTime, averageLatency) = await ExecuteWorkloadAsync(service, workload);

        await service.GetByIdAsync(1);
        var ttlProbeCallsBefore = repository.TotalCalls;
        await Task.Delay(ttl + TimeSpan.FromMilliseconds(250));
        await service.GetByIdAsync(1);
        var ttlProbeCallsAfter = repository.TotalCalls;

        return new ScenarioResult(
            Name: "С кэшем",
            TotalRequests: workload.Count,
            TotalTime: totalTime,
            AverageLatencyMs: averageLatency,
            DatabaseCalls: repository.TotalCalls,
            CacheHits: service.CacheHits,
            CacheMisses: service.CacheMisses,
            ProfilerSnapshot: repository.Profiler.BuildSnapshot(),
            TtlProbeCallsBefore: ttlProbeCallsBefore,
            TtlProbeCallsAfter: ttlProbeCallsAfter);
    }

    public static void PrintProfiler(QueryProfilerSnapshot snapshot)
    {
        Console.WriteLine("Наиболее частые запросы:");
        foreach (var stat in snapshot.TopByFrequency)
        {
            Console.WriteLine(
                $"- {stat.Query,-12} calls={stat.Calls,3}, avg={stat.AverageMs,6:0.00} ms, max={stat.MaxMs,6:0.00} ms");
        }

        Console.WriteLine("Самые медленные запросы (по average):");
        foreach (var stat in snapshot.TopByAverageLatency)
        {
            Console.WriteLine(
                $"- {stat.Query,-12} calls={stat.Calls,3}, avg={stat.AverageMs,6:0.00} ms, max={stat.MaxMs,6:0.00} ms");
        }
    }

    public static void PrintComparison(ScenarioResult withoutCache, ScenarioResult withCache)
    {
        Console.WriteLine(
            $"Без кэша: время={withoutCache.TotalTime.TotalMilliseconds:0.00} ms, " +
            $"avg={withoutCache.AverageLatencyMs:0.00} ms, DB calls={withoutCache.DatabaseCalls}");
        Console.WriteLine(
            $"С кэшем:  время={withCache.TotalTime.TotalMilliseconds:0.00} ms, " +
            $"avg={withCache.AverageLatencyMs:0.00} ms, DB calls={withCache.DatabaseCalls}, " +
            $"cache hits={withCache.CacheHits}, cache misses={withCache.CacheMisses}");

        var timeReduction = GetReductionPercent(withoutCache.TotalTime.TotalMilliseconds, withCache.TotalTime.TotalMilliseconds);
        var dbReduction = GetReductionPercent(withoutCache.DatabaseCalls, withCache.DatabaseCalls);

        Console.WriteLine($"Снижение общего времени: {timeReduction:0.00}%");
        Console.WriteLine($"Снижение числа обращений к БД: {dbReduction:0.00}%");
    }

    private static async Task<(TimeSpan TotalTime, double AverageLatencyMs)> ExecuteWorkloadAsync(
        IProductQueryService service,
        IReadOnlyList<int> workload)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var requestLatencies = new List<double>(workload.Count);

        foreach (var productId in workload)
        {
            var singleRequestStopwatch = Stopwatch.StartNew();
            _ = await service.GetByIdAsync(productId);
            singleRequestStopwatch.Stop();
            requestLatencies.Add(singleRequestStopwatch.Elapsed.TotalMilliseconds);
        }

        totalStopwatch.Stop();
        return (totalStopwatch.Elapsed, requestLatencies.Average());
    }

    private static double GetReductionPercent(double before, double after)
    {
        if (before <= 0)
        {
            return 0;
        }

        return (before - after) / before * 100;
    }
}
