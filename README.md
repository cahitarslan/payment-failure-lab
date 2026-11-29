**English** | [Türkçe](README.tr.md)

<p align="center">
  <img src="docs/assets/banner.png" alt="payment-failure-lab: nine ways payments lose money, reproduced on a real PostgreSQL, measured, then fixed." width="100%">
</p>

<p align="center">
  <a href="https://github.com/cahitarslan/payment-failure-lab/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/cahitarslan/payment-failure-lab/actions/workflows/ci.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT" src="https://img.shields.io/badge/license-MIT-d1342b?labelColor=1c1b19"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-d1342b?labelColor=1c1b19&logo=dotnet&logoColor=white">
  <img alt="PostgreSQL 16" src="https://img.shields.io/badge/PostgreSQL-16-d1342b?labelColor=1c1b19&logo=postgresql&logoColor=white">
  <img alt="10 runs, median" src="https://img.shields.io/badge/runs-10%20(median)-1e7a4c?labelColor=1c1b19">
</p>

<p align="center">
  <a href="#results"><b>Results</b></a> ·
  <a href="#scenarios-and-patterns">Scenarios</a> ·
  <a href="#running">Run it</a> ·
  <a href="https://cahitarslan.com/en/blog/where-payment-systems-lose-money/"><b>Article</b></a> ·
  <a href="https://github.com/cahitarslan/payment-core">payment-core</a>
</p>

# payment-failure-lab

A small lab that measures, on a real PostgreSQL, nine ways a payment system loses money, charges twice or creates money out of thin air. Every scenario runs twice (sometimes four times): with the code most people write first, and with the pattern that closes the hole. Then the money is counted.

This repository is the measurement code for the article [Where payment systems lose money](https://cahitarslan.com/en/blog/where-payment-systems-lose-money/).

This is a simulation. There is no real card data and no real bank. The bank, timeouts and crashes are simulated in memory. The database part is real: locks, unique constraints and concurrency are PostgreSQL's own.

> The fixes measured here are put together in one working system in **[payment-core](https://github.com/cahitarslan/payment-core)**: a double-entry ledger, idempotent payments and safe payouts.

## How it works

```mermaid
flowchart LR
    s[Scenario] --> n[Naive variant]
    s --> p[Protected variant]
    n --> db[(PostgreSQL 16)]
    p --> db
    fake[Simulated bank,<br>timeouts, crashes] -.-> n
    fake -.-> p
    db --> c[Count the money:<br>charges, balances, ledger]
    c --> r[results.json<br>summary.md]
```

## Results

<p align="center">
  <img src="docs/assets/results.png" alt="Wrong outcomes per scenario, unprotected against protected: 950 against 0 duplicate charges, 400 against 0 overdrafts, 256 against 0 deadlocks, 50 against 0 double charges after a bank timeout, 48 against 0 lost orders, 760 against 0 wrong webhook results, 20 against 0 over-refunded payments, 2,716 against 0 rounding errors, 55 against 3 reconciliation differences." width="100%">
</p>

Median of 10 runs. PostgreSQL 16.15, .NET 10, 4 cores, 27 November 2026. Raw data: [results/results.json](results/results.json), table: [results/summary.md](results/summary.md).

| # | Scenario | Unprotected | Protected |
|---|---|---|---|
| 1 | Same payment 20 times at once (50 orders, 1,000 requests) | 1,000 charges, 950 extra. Even "check first, then pay" made 348 extra | Key and payment in one transaction: 50 charges |
| 2 | 30 payments of 1 TL against a 10 TL balance (20 wallets) | All 600 went through. Either 551.50 TL appeared from nowhere or wallets went 400 TL negative | Row lock or conditional update: exactly 200 |
| 3 | Opposite transfers between the same two wallets (400 requests) | 256 payments killed by deadlock, 28 seconds | Lock in id order: 0 killed, 0.4 seconds |
| 4 | Bank timeouts, half after taking the money (1,000 orders) | 50 customers charged twice | Reference and status query: 0 |
| 5 | Crash between saving the payment and publishing, 5% (1,000 orders) | 48 orders paid but shipping never heard about them | Outbox + inbox: 0 lost, 0 shipped twice |
| 6 | Webhooks duplicated and out of order (2,600 deliveries) | Merchant credited 13,075 TL too much, 501 payments with a wrong status | Event id + state machine: 0 |
| 7 | 20 concurrent partial refunds on one payment (20 payments) | 377 refunds instead of 200, 177 TL refunded too much | Locked running total: exactly 200 |
| 8 | Commission and 3 instalments over 1 million amounts | With double, 2,716 commissions off by 1 kuruş at 3 of 5 rates; rounding each instalment breaks the total for two thirds of amounts | decimal and remainder allocation: 0 |
| 9 | End-of-day reconciliation | 55 differences in the unprotected pipeline | Only the bank's own reversals (3) in the protected pipeline |

No protected variant produced a single wrong outcome in any of the 10 runs. The tests check this on every run.

## Scenarios and patterns

| File | Unprotected | Protected |
|---|---|---|
| [S01DuplicateRequests.cs](src/PaymentFailureLab/Scenarios/S01DuplicateRequests.cs) | Process every request; or check the key first, then write (Redis style) | `Idempotency-Key` in the same transaction as the payment, `INSERT ... ON CONFLICT DO NOTHING` |
| [S02Overdraft.cs](src/PaymentFailureLab/Scenarios/S02Overdraft.cs) | Read the balance, decide in code, write | `SELECT ... FOR UPDATE` or `UPDATE ... WHERE balance >= amount` |
| [S03Deadlock.cs](src/PaymentFailureLab/Scenarios/S03Deadlock.cs) | Lock the payer first, then the payee | Lock both rows in one query, in id order |
| [S04BankTimeout.cs](src/PaymentFailureLab/Scenarios/S04BankTimeout.cs) | Timeout = failed, the customer retries | One reference per payment, an "unknown" status, ask the bank before retrying |
| [S05DualWrite.cs](src/PaymentFailureLab/Scenarios/S05DualWrite.cs) | Save then publish / publish then save | Transactional outbox + inbox at the consumer |
| [S06Webhooks.cs](src/PaymentFailureLab/Scenarios/S06Webhooks.cs) | Apply every event | Store the event id, status only moves forward, money moves only on a transition |
| [S07Refunds.cs](src/PaymentFailureLab/Scenarios/S07Refunds.cs) | Sum previous refunds, compare, insert | Locked refund total on the payment row |
| [S08Rounding.cs](src/PaymentFailureLab/Scenarios/S08Rounding.cs) | `double` and rounding each instalment on its own | `decimal` / integer kuruş and allocating the remainder |
| [S09Reconciliation.cs](src/PaymentFailureLab/Scenarios/S09Reconciliation.cs) | — | Compare the bank's records with the ledger, charge by charge |

## Running

Requirements: .NET 10 SDK and PostgreSQL 16 (or Docker).

```bash
docker compose up -d
dotnet test
dotnet run --project src/PaymentFailureLab -c Release -- --runs 10
```

Another server: `LAB_POSTGRES="Host=...;Username=...;Password=..."`. One scenario: `--only 04-bank-timeout`. A full run takes about 8 minutes on 4 cores, mostly PostgreSQL's 1-second deadlock detection.

## Limits

- Failure rates (5% timeouts, 5% crashes, 30% duplicated webhooks) are chosen to make the mechanism visible, not measured from the real world. Real rates are much lower, but at millions of transactions a day, rare happens daily.
- Concurrency results vary between runs (min-max in the table). Protected variants never did.
- The simulated bank does not model any real bank API.
- Code and measurements were prepared together with Claude Code.

## License

[MIT](LICENSE)
