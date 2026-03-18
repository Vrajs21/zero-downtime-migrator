# zero-downtime-migrator

> A production-grade demonstration of how Stripe achieves 99.999% uptime during live database migrations — built with ASP.NET Core + vanilla Angular-style frontend.

![Demo](https://img.shields.io/badge/demo-live-brightgreen) ![.NET](https://img.shields.io/badge/.NET-8.0-512BD4) ![License](https://img.shields.io/badge/license-MIT-blue)

---

## What this is

Most systems migrate databases the naive way: take the service down, move the data, bring it back up. That costs minutes — sometimes hours — of downtime.

This project demonstrates the approach Stripe uses to migrate millions of documents with **zero downtime and instant rollback**. The entire migration happens in the background while the API keeps serving traffic normally.

---

## How it works (plain English)

The migration runs in 5 silent phases:

| Phase | What happens | User impact |
|-------|-------------|-------------|
| **Dual write** | Every new write goes to both old and new collection | None |
| **Backfill** | A background worker copies old records across in batches | None |
| **Verify** | A checker compares checksums between both collections | None |
| **Cutover ready** | Divergence hits 0% — ops approves the flip | None |
| **Completed** | One flag update redirects all reads to the new collection | **Atomic — ~1ms** |

If anything goes wrong at any stage, one button rolls back instantly — because the old collection was always kept current.

---

## Tech stack

| Layer | Technology |
|-------|-----------|
| Backend API | ASP.NET Core 8 Minimal API |
| Migration engine | C# background services |
| Database pattern | SQL Server (simulated in-memory for demo) |
| Frontend | Angular-style SPA (single HTML file, zero dependencies) |
| Real-time updates | Polling every 1.8s |

---

## Getting started

**Requirements:** .NET 8 SDK

```bash
git clone https://github.com/your-username/zero-downtime-migrator
cd zero-downtime-migrator
```

**Terminal 1 — API:**
```bash
cd backend
dotnet run
# → http://localhost:5050
```

**Terminal 2 — Frontend:**
```bash
cd frontend
# Just open index.html in your browser
# or serve it:
npx serve .
```

---

## Demo walkthrough

1. Open `frontend/index.html` in your browser
2. Click **Start Migration** — the WAL stream lights up with `DUAL_WRITE` entries
3. Watch the **Backfill** progress bar fill as old records are copied
4. Watch the **Divergence** meter count down from 100% → 0%
5. When it hits 0%, click **Approve Cutover** — the document table silently switches source
6. Click **Rollback** at any point to see instant recovery

---

## Project structure

```
zero-downtime-migrator/
├── backend/
│   ├── Program.cs              ASP.NET Core API + full migration engine
│   └── StripeDemo.Api.csproj
├── frontend/
│   └── index.html              Complete SPA — phase stepper, WAL stream,
│                               live documents table, consistency reports
└── README.md
```

### API endpoints

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/api/status` | Current migration state |
| `POST` | `/api/migration/start` | Begin migration |
| `POST` | `/api/migration/approve-cutover` | Flip reads to new collection |
| `POST` | `/api/migration/rollback` | Restore reads to old collection |
| `POST` | `/api/migration/reset` | Reset simulation |
| `GET` | `/api/documents` | Paginated document list |
| `GET` | `/api/wal` | Write-ahead log entries |
| `GET` | `/api/consistency-reports` | Checker history |
| `GET` | `/api/shards` | Shard registry |

---

## Key concepts implemented

- **Write-ahead log (WAL)** — every mutation is appended atomically before ACK
- **Dual-write** — live traffic writes to both collections during migration
- **Cursor-based backfill** — resumable from exact position after a crash
- **Checksum verification** — SHA-256 comparison catches any field-level divergence
- **Feature flag cutover** — one DB row update, propagated in ~5 seconds
- **Hot standby** — old collection kept current throughout for instant rollback

---

## Inspired by

- [Stripe's engineering blog on document databases](https://stripe.com/blog/online-migrations)
- Martin Fowler's *Parallel Change* pattern
- The expand/contract migration technique

---

## License

MIT — see [LICENSE](LICENSE)
