using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
builder.Services.AddSingleton<MigrationEngine>();

var app = builder.Build();
app.UseCors();

// Kick off the simulation engine
var engine = app.Services.GetRequiredService<MigrationEngine>();

// ── Routes ────────────────────────────────────────────────────────────────────

app.MapGet("/api/status", (MigrationEngine e) => Results.Json(e.GetStatus()));

app.MapPost("/api/migration/start", (MigrationEngine e) =>
{
    e.StartMigration();
    return Results.Ok(e.GetStatus());
});

app.MapPost("/api/migration/approve-cutover", (MigrationEngine e) =>
{
    var ok = e.ApproveCutover();
    return ok ? Results.Ok(e.GetStatus()) : Results.BadRequest("Not ready for cutover");
});

app.MapPost("/api/migration/rollback", (MigrationEngine e) =>
{
    e.Rollback();
    return Results.Ok(e.GetStatus());
});

app.MapPost("/api/migration/reset", (MigrationEngine e) =>
{
    e.Reset();
    return Results.Ok(e.GetStatus());
});

app.MapGet("/api/documents", (MigrationEngine e, int page = 1, int size = 10) =>
    Results.Json(e.GetDocuments(page, size)));

app.MapGet("/api/consistency-reports", (MigrationEngine e) =>
    Results.Json(e.GetConsistencyReports()));

app.MapGet("/api/wal", (MigrationEngine e) =>
    Results.Json(e.GetWalEntries()));

app.MapGet("/api/shards", (MigrationEngine e) =>
    Results.Json(e.GetShards()));

app.Run("http://localhost:5050");

// ── Migration Engine (in-memory simulation) ───────────────────────────────────

public class MigrationEngine
{
    private readonly object _lock = new();
    private MigrationState _state = new();
    private Timer? _ticker;

    public MigrationEngine() => SeedDocuments();

    private void SeedDocuments()
    {
        var rng = new Random(42);
        var statuses = new[] { "succeeded", "pending", "failed" };
        var currencies = new[] { "usd", "eur", "gbp", "jpy" };
        for (int i = 0; i < 120; i++)
        {
            var doc = new DocumentRow
            {
                Id = $"pay_{i:D6}",
                Collection = "payments_v1",
                Amount = rng.Next(100, 99999),
                Currency = currencies[rng.Next(currencies.Length)],
                Status = statuses[rng.Next(statuses.Length)],
                Version = 1,
                Checksum = Guid.NewGuid().ToString("N")[..16],
                CreatedAt = DateTime.UtcNow.AddHours(-rng.Next(1, 720)),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-rng.Next(1, 60))
            };
            _state.OldCollection[doc.Id] = doc;
        }
        _state.TotalDocuments = _state.OldCollection.Count;
    }

    public void StartMigration()
    {
        lock (_lock)
        {
            if (_state.Phase != "NotStarted") return;
            _state.Phase = "DualWrite";
            _state.StartedAt = DateTime.UtcNow;
            _state.JobId = Guid.NewGuid().ToString("N")[..8].ToUpper();
            AddWal("SYSTEM", "MIGRATION_START", $"Job {_state.JobId} started — dual-write activated");
        }
        _ticker = new Timer(Tick, null, 0, 1200);
    }

    private void Tick(object? _)
    {
        lock (_lock)
        {
            switch (_state.Phase)
            {
                case "DualWrite":
                    SimulateNewWrites();
                    _state.Phase = "Backfilling";
                    break;

                case "Backfilling":
                    BackfillBatch();
                    break;

                case "Verifying":
                    RunConsistencyCheck();
                    break;

                case "CutoverReads":
                case "Completed":
                case "RolledBack":
                    SimulateNewWrites();
                    break;
            }
        }
    }

    private void SimulateNewWrites()
    {
        var rng = new Random();
        int count = rng.Next(1, 4);
        for (int i = 0; i < count; i++)
        {
            var id = $"pay_{DateTime.UtcNow.Ticks % 999999:D6}";
            var doc = new DocumentRow
            {
                Id = id, Collection = "payments_v1",
                Amount = rng.Next(100, 9999), Currency = "usd",
                Status = "succeeded", Version = 1,
                Checksum = Guid.NewGuid().ToString("N")[..16],
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            _state.OldCollection[id] = doc;

            // Dual write to new collection if migration active
            if (_state.Phase is "Backfilling" or "Verifying" or "CutoverReads" or "Completed")
            {
                var newDoc = doc with { Collection = "payments_v2" };
                _state.NewCollection[id] = newDoc;
                AddWal(id, "DUAL_WRITE", $"Written to both collections — {id}");
            }
            else
            {
                AddWal(id, "INSERT", $"Written to payments_v1 — {id}");
            }
            _state.TotalDocuments = _state.OldCollection.Count;
        }
    }

    private void BackfillBatch()
    {
        var remaining = _state.OldCollection.Keys
            .Where(k => !_state.NewCollection.ContainsKey(k))
            .Take(8).ToList();

        if (!remaining.Any())
        {
            _state.Phase = "Verifying";
            AddWal("BACKFILL", "PHASE_CHANGE", "Backfill complete → entering Verifying phase");
            return;
        }

        foreach (var id in remaining)
        {
            var src = _state.OldCollection[id];
            _state.NewCollection[id] = src with { Collection = "payments_v2" };
            _state.BackfilledCount++;
        }
        _state.BackfillCursor = remaining.Last();
        AddWal("BACKFILL", "BATCH", $"Copied {remaining.Count} docs — cursor: {_state.BackfillCursor}");
        SimulateNewWrites();
    }

    private void RunConsistencyCheck()
    {
        var sample = _state.OldCollection.Keys.Take(30).ToList();
        int divergent = 0;
        var divergentIds = new List<string>();

        foreach (var id in sample)
        {
            bool exists = _state.NewCollection.ContainsKey(id);
            bool match = exists && _state.NewCollection[id].Checksum == _state.OldCollection[id].Checksum;
            if (!match) { divergent++; divergentIds.Add(id); }
        }

        double rate = sample.Count == 0 ? 0 : (double)divergent / sample.Count * 100;
        _state.DivergenceRate = Math.Round(rate, 2);

        var report = new ConsistencyReport
        {
            Id = _state.ConsistencyReports.Count + 1,
            GeneratedAt = DateTime.UtcNow,
            Sampled = sample.Count,
            Matching = sample.Count - divergent,
            Divergent = divergent,
            DivergenceRate = _state.DivergenceRate,
            IsReady = divergent == 0
        };
        _state.ConsistencyReports.Insert(0, report);
        if (_state.ConsistencyReports.Count > 20) _state.ConsistencyReports.RemoveAt(20);

        AddWal("CHECKER", "CONSISTENCY_CHECK",
            $"Sampled {sample.Count} docs — divergence {_state.DivergenceRate:F1}% — ready={report.IsReady}");

        if (report.IsReady)
        {
            _state.Phase = "CutoverReads";
            _state.ReadSource = "shadow";
            AddWal("CHECKER", "SHADOW_MODE", "Divergence = 0% — shadow read mode activated. Awaiting approval.");
        }

        SimulateNewWrites();
    }

    public bool ApproveCutover()
    {
        lock (_lock)
        {
            if (_state.Phase != "CutoverReads") return false;
            _state.Phase = "Completed";
            _state.ReadSource = "new";
            _state.CompletedAt = DateTime.UtcNow;
            AddWal("OPS", "CUTOVER_APPROVED", "Read source flipped to payments_v2 — migration complete");
            return true;
        }
    }

    public void Rollback()
    {
        lock (_lock)
        {
            _state.Phase = "RolledBack";
            _state.ReadSource = "old";
            AddWal("OPS", "ROLLBACK", "Read source restored to payments_v1 — rollback complete");
            _ticker?.Dispose();
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _ticker?.Dispose();
            _state = new MigrationState();
            SeedDocuments();
        }
    }

    private void AddWal(string docId, string op, string note)
    {
        _state.WalEntries.Insert(0, new WalEntry
        {
            Seq = ++_state.WalSeq,
            DocumentId = docId, Operation = op,
            Note = note, Timestamp = DateTime.UtcNow
        });
        if (_state.WalEntries.Count > 60) _state.WalEntries.RemoveAt(60);
    }

    public StatusResponse GetStatus()
    {
       
        lock (_lock) { return _state.ToResponse(); }
    }

    public object GetDocuments(int page, int size)
    {
        lock (_lock)
        {
            var src = _state.ReadSource == "new" ? _state.NewCollection : _state.OldCollection;
            var docs = src.Values.OrderByDescending(d => d.CreatedAt)
                .Skip((page - 1) * size).Take(size).ToList();
            return new { docs, total = src.Count, readSource = _state.ReadSource, page, size };
        }
    }

    public List<ConsistencyReport> GetConsistencyReports()
    {
        lock (_lock) { return _state.ConsistencyReports.ToList(); }
    }

    public List<WalEntry> GetWalEntries()
    {
        lock (_lock) { return _state.WalEntries.ToList(); }
    }

    public List<ShardInfo> GetShards()
    {
        return new List<ShardInfo>
        {
            new() { ShardId = 0, Status = "healthy", IsLeader = true, Replicas = 2, Docs = 30 },
            new() { ShardId = 1, Status = "healthy", IsLeader = true, Replicas = 2, Docs = 28 },
            new() { ShardId = 2, Status = "degraded", IsLeader = true, Replicas = 1, Docs = 31 },
            new() { ShardId = 3, Status = "healthy", IsLeader = true, Replicas = 2, Docs = 31 },
        };
    }
}

// ── State & DTOs ──────────────────────────────────────────────────────────────

public class MigrationState
{
    public string JobId { get; set; } = "";
    public string Phase { get; set; } = "NotStarted";
    public string ReadSource { get; set; } = "old";
    public int TotalDocuments { get; set; }
    public int BackfilledCount { get; set; }
    public double DivergenceRate { get; set; } = 100;
    public string BackfillCursor { get; set; } = "";
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public long WalSeq { get; set; }
    public ConcurrentDictionary<string, DocumentRow> OldCollection { get; } = new();
    public ConcurrentDictionary<string, DocumentRow> NewCollection { get; } = new();
    public List<ConsistencyReport> ConsistencyReports { get; } = new();
    public List<WalEntry> WalEntries { get; } = new();

    public StatusResponse ToResponse() => new()
    {
        JobId = JobId, Phase = Phase, ReadSource = ReadSource,
        TotalDocuments = TotalDocuments, BackfilledCount = BackfilledCount,
        NewCollectionCount = NewCollection.Count,
        DivergenceRate = DivergenceRate,
        BackfillProgress = TotalDocuments == 0 ? 0
            : Math.Round((double)NewCollection.Count / TotalDocuments * 100, 1),
        StartedAt = StartedAt, CompletedAt = CompletedAt,
        BackfillCursor = BackfillCursor,
        LatestWalSeq = WalSeq,
        IsReadyForCutover = Phase == "CutoverReads",
    };
}

public record DocumentRow
{
    public string Id { get; init; } = "";
    public string Collection { get; init; } = "";
    public int Amount { get; init; }
    public string Currency { get; init; } = "usd";
    public string Status { get; init; } = "";
    public int Version { get; init; }
    public string Checksum { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

public class StatusResponse
{
    public string JobId { get; set; } = "";
    public string Phase { get; set; } = "NotStarted";
    public string ReadSource { get; set; } = "old";
    public int TotalDocuments { get; set; }
    public int BackfilledCount { get; set; }
    public int NewCollectionCount { get; set; }
    public double DivergenceRate { get; set; }
    public double BackfillProgress { get; set; }
    public string BackfillCursor { get; set; } = "";
    public long LatestWalSeq { get; set; }
    public bool IsReadyForCutover { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public class ConsistencyReport
{
    public int Id { get; set; }
    public DateTime GeneratedAt { get; set; }
    public int Sampled { get; set; }
    public int Matching { get; set; }
    public int Divergent { get; set; }
    public double DivergenceRate { get; set; }
    public bool IsReady { get; set; }
}

public class WalEntry
{
    public long Seq { get; set; }
    public string DocumentId { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime Timestamp { get; set; }
}

public class ShardInfo
{
    public int ShardId { get; set; }
    public string Status { get; set; } = "healthy";
    public bool IsLeader { get; set; }
    public int Replicas { get; set; }
    public int Docs { get; set; }
}
