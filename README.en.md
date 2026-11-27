# payment-failure-lab

[Türkçe](README.md)

A small lab that measures, on a real PostgreSQL, nine ways a payment system loses money, charges twice or creates money out of thin air. Every scenario runs twice (sometimes four times): with the code most people write first, and with the pattern that closes the hole. Then the money is counted.

This repository is the measurement code for the article [Where payment systems lose money](https://cahitarslan.com/en/blog/where-payment-systems-lose-money/).

This is a simulation. There is no real card data and no real bank. The bank, timeouts and crashes are simulated in memory. The database part is real: locks, unique constraints and concurrency are PostgreSQL's own.

## Results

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
