using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;

const int requestsCount = 800;
var customerCardTtl = TimeSpan.FromSeconds(3);
var segmentListTtl = TimeSpan.FromSeconds(2);
var workload = WorkloadBuilder.BuildCustomerRequests(requestsCount, seed: 73);

Console.WriteLine("=== Задание «Кэш 2»: Клиенты ===");
Console.WriteLine($"Всего запросов: {workload.Count}");
Console.WriteLine();

var noCache = await CustomerBenchmark.RunWithoutCacheAsync(workload);
var withCache = await CustomerBenchmark.RunWithCacheAsync(workload, customerCardTtl, segmentListTtl);

Console.WriteLine("1) Анализ (профилирование без кэша)");
CustomerBenchmark.PrintProfiler(noCache.ProfilerSnapshot);
Console.WriteLine();

Console.WriteLine("2) Реализация");
Console.WriteLine($"Кэшируемые данные: карточка клиента по Id и список клиентов по сегменту.");
Console.WriteLine($"TTL карточки клиента: {customerCardTtl.TotalSeconds:0.#} сек.");
Console.WriteLine($"TTL списка по сегменту: {segmentListTtl.TotalSeconds:0.#} сек.");
Console.WriteLine();

Console.WriteLine("3) Сравнение производительности");
CustomerBenchmark.PrintComparison(noCache, withCache);
Console.WriteLine();

Console.WriteLine("4) Проверка TTL");
Console.WriteLine($"DB-вызовов до ожидания TTL: {withCache.TtlProbeCallsBefore}");
Console.WriteLine($"DB-вызовов после ожидания TTL и повторного запроса: {withCache.TtlProbeCallsAfter}");
Console.WriteLine(
    withCache.TtlProbeCallsAfter == withCache.TtlProbeCallsBefore + 1
        ? "TTL подтвержден: кэш по сегменту обновился после истечения времени жизни."
        : "TTL не подтвердился в текущем запуске.");

enum CustomerSegment
{
    Vip,
    Regular,
    New,
    Dormant
}

sealed record Customer(int Id, string FullName, CustomerSegment Segment, string City);

abstract record CustomerRequest
{
    public sealed record ById(int CustomerId) : CustomerRequest;
    public sealed record BySegment(CustomerSegment Segment) : CustomerRequest;
}

interface ICustomerRepository
{
    Task<Customer> GetByIdAsync(int customerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Customer>> GetBySegmentAsync(CustomerSegment segment, CancellationToken cancellationToken = default);
    int TotalCalls { get; }
    QueryProfiler Profiler { get; }
}

interface ICustomerQueryService
{
    Task<Customer> GetByIdAsync(int customerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Customer>> GetBySegmentAsync(CustomerSegment segment, CancellationToken cancellationToken = default);
}

sealed class FakeCustomerRepository : ICustomerRepository
{
    private readonly IReadOnlyDictionary<int, Customer> _customersById;

    public FakeCustomerRepository(IReadOnlyDictionary<int, Customer> customersById)
    {
        _customersById = customersById;
    }

    public int TotalCalls { get; private set; }
    public QueryProfiler Profiler { get; } = new();

    public async Task<Customer> GetByIdAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        TotalCalls++;
        await Task.Delay(GetIdDelayMs(customerId), cancellationToken);

        if (!_customersById.TryGetValue(customerId, out var customer))
        {
            throw new KeyNotFoundException($"Customer with id={customerId} not found.");
        }

        stopwatch.Stop();
        Profiler.AddSample($"customer:id:{customerId}", stopwatch.Elapsed.TotalMilliseconds);
        return customer;
    }

    public async Task<IReadOnlyList<Customer>> GetBySegmentAsync(CustomerSegment segment, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        TotalCalls++;
        await Task.Delay(GetSegmentDelayMs(segment), cancellationToken);

        var result = _customersById.Values.Where(x => x.Segment == segment).ToList();

        stopwatch.Stop();
        Profiler.AddSample($"customer:segment:{segment}", stopwatch.Elapsed.TotalMilliseconds);
        return result;
    }

    private static int GetIdDelayMs(int customerId) =>
        customerId switch
        {
            <= 20 => 8,
            <= 80 => 5,
            _ => 3
        };

    private static int GetSegmentDelayMs(CustomerSegment segment) =>
        segment switch
        {
            CustomerSegment.Vip => 18,
            CustomerSegment.Regular => 14,
            CustomerSegment.New => 12,
            CustomerSegment.Dormant => 10,
            _ => 12
        };
}

sealed class DirectCustomerQueryService : ICustomerQueryService
{
    private readonly ICustomerRepository _repository;

    public DirectCustomerQueryService(ICustomerRepository repository)
    {
        _repository = repository;
    }

    public Task<Customer> GetByIdAsync(int customerId, CancellationToken cancellationToken = default) =>
        _repository.GetByIdAsync(customerId, cancellationToken);

    public Task<IReadOnlyList<Customer>> GetBySegmentAsync(CustomerSegment segment, CancellationToken cancellationToken = default) =>
        _repository.GetBySegmentAsync(segment, cancellationToken);
}

sealed class CachedCustomerQueryService : ICustomerQueryService, IDisposable
{
    private readonly ICustomerRepository _repository;
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _cardTtl;
    private readonly TimeSpan _segmentTtl;

    public CachedCustomerQueryService(ICustomerRepository repository, TimeSpan cardTtl, TimeSpan segmentTtl)
    {
        _repository = repository;
        _cardTtl = cardTtl;
        _segmentTtl = segmentTtl;
        _cache = new MemoryCache(new MemoryCacheOptions());
    }

    public int CacheHits { get; private set; }
    public int CacheMisses { get; private set; }

    public async Task<Customer> GetByIdAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var key = $"customer-card:{customerId}";
        if (_cache.TryGetValue<Customer>(key, out var cachedCustomer))
        {
            CacheHits++;
            return cachedCustomer!;
        }

        CacheMisses++;
        var customer = await _repository.GetByIdAsync(customerId, cancellationToken);
        _cache.Set(
            key,
            customer,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = _cardTtl
            });
        return customer;
    }

    public async Task<IReadOnlyList<Customer>> GetBySegmentAsync(CustomerSegment segment, CancellationToken cancellationToken = default)
    {
        var key = $"customer-segment:{segment}";
        if (_cache.TryGetValue<IReadOnlyList<Customer>>(key, out var cachedCustomers))
        {
            CacheHits++;
            return cachedCustomers!;
        }

        CacheMisses++;
        var customers = await _repository.GetBySegmentAsync(segment, cancellationToken);
        _cache.Set(
            key,
            customers,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = _segmentTtl
            });
        return customers;
    }

    public void Dispose() => (_cache as MemoryCache)?.Dispose();
}

static class CustomerDataSource
{
    private static readonly string[] Cities = ["New York", "Chicago", "Austin", "Seattle", "Boston"];

    public static IReadOnlyDictionary<int, Customer> CreateCustomers()
    {
        var result = new Dictionary<int, Customer>();

        for (var id = 1; id <= 300; id++)
        {
            var segment = (id % 10) switch
            {
                0 => CustomerSegment.Vip,
                <= 4 => CustomerSegment.Regular,
                <= 7 => CustomerSegment.New,
                _ => CustomerSegment.Dormant
            };

            result[id] = new Customer(
                Id: id,
                FullName: $"Customer {id}",
                Segment: segment,
                City: Cities[(id - 1) % Cities.Length]);
        }

        return result;
    }
}

static class WorkloadBuilder
{
    public static IReadOnlyList<CustomerRequest> BuildCustomerRequests(int count, int seed)
    {
        var random = new Random(seed);
        var requests = new List<CustomerRequest>(count);

        for (var i = 0; i < count; i++)
        {
            var bucket = random.Next(100);
            if (bucket < 50)
            {
                var segment = bucket switch
                {
                    < 30 => CustomerSegment.Vip,
                    < 45 => CustomerSegment.Regular,
                    < 48 => CustomerSegment.New,
                    _ => CustomerSegment.Dormant
                };
                requests.Add(new CustomerRequest.BySegment(segment));
                continue;
            }

            var customerId =
                bucket < 85 ? random.Next(1, 41) :
                random.Next(41, 301);
            requests.Add(new CustomerRequest.ById(customerId));
        }

        return requests;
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

static class CustomerBenchmark
{
    public static async Task<ScenarioResult> RunWithoutCacheAsync(IReadOnlyList<CustomerRequest> workload)
    {
        var repository = new FakeCustomerRepository(CustomerDataSource.CreateCustomers());
        var service = new DirectCustomerQueryService(repository);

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

    public static async Task<ScenarioResult> RunWithCacheAsync(
        IReadOnlyList<CustomerRequest> workload,
        TimeSpan customerCardTtl,
        TimeSpan segmentListTtl)
    {
        var repository = new FakeCustomerRepository(CustomerDataSource.CreateCustomers());
        using var service = new CachedCustomerQueryService(repository, customerCardTtl, segmentListTtl);

        var (totalTime, averageLatency) = await ExecuteWorkloadAsync(service, workload);

        await service.GetBySegmentAsync(CustomerSegment.Vip);
        var ttlProbeCallsBefore = repository.TotalCalls;
        await Task.Delay(segmentListTtl + TimeSpan.FromMilliseconds(250));
        await service.GetBySegmentAsync(CustomerSegment.Vip);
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
                $"- {stat.Query,-26} calls={stat.Calls,3}, avg={stat.AverageMs,6:0.00} ms, max={stat.MaxMs,6:0.00} ms");
        }

        Console.WriteLine("Самые медленные запросы (по average):");
        foreach (var stat in snapshot.TopByAverageLatency)
        {
            Console.WriteLine(
                $"- {stat.Query,-26} calls={stat.Calls,3}, avg={stat.AverageMs,6:0.00} ms, max={stat.MaxMs,6:0.00} ms");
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
        ICustomerQueryService service,
        IReadOnlyList<CustomerRequest> workload)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var requestLatencies = new List<double>(workload.Count);

        foreach (var request in workload)
        {
            var singleRequestStopwatch = Stopwatch.StartNew();

            switch (request)
            {
                case CustomerRequest.ById byId:
                    _ = await service.GetByIdAsync(byId.CustomerId);
                    break;
                case CustomerRequest.BySegment bySegment:
                    _ = await service.GetBySegmentAsync(bySegment.Segment);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(request), request, "Unknown request type");
            }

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
