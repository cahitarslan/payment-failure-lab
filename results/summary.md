# Results (10 runs per scenario)

PostgreSQL 16.15 (Ubuntu 16.15-0ubuntu0.24.04.1), .NET 10.0.15, 4 CPUs, 2026-11-27 20:53:53Z.

| Scenario | Variant | Protected | Requests | Incidents (median, min-max) | Wrong money, kuruş (median, min-max) |
|---|---|---|---:|---:|---:|
| 01-duplicate-requests | no-protection | no | 1000 | 950 (950-950) | 950,000 (950,000-950,000) |
| 01-duplicate-requests | check-then-pay | no | 1000 | 348 (330-397) | 348,000 (330,000-397,000) |
| 01-duplicate-requests | key-in-same-transaction | yes | 1000 | 0 (0-0) | 0 (0-0) |
| 02-overdraft | read-then-write | no | 600 | 400 (400-400) | 55,150 (54,800-55,800) |
| 02-overdraft | check-then-decrement | no | 600 | 400 (397-400) | 40,000 (39,700-40,000) |
| 02-overdraft | row-lock | yes | 600 | 0 (0-0) | 0 (0-0) |
| 02-overdraft | conditional-update | yes | 600 | 0 (0-0) | 0 (0-0) |
| 03-deadlock | lock-payer-first | no | 400 | 256 (57-352) | 0 (0-0) |
| 03-deadlock | lock-in-id-order | yes | 400 | 0 (0-0) | 0 (0-0) |
| 04-bank-timeout | mark-failed-and-retry | no | 1000 | 50 (45-55) | 1,325,000 (1,175,000-1,400,000) |
| 04-bank-timeout | reference-and-status-query | yes | 1000 | 0 (0-0) | 0 (0-0) |
| 05-dual-write | commit-then-publish | no | 1000 | 48 (37-56) | 0 (0-0) |
| 05-dual-write | publish-then-commit | no | 1000 | 48 (37-56) | 0 (0-0) |
| 05-dual-write | outbox | no | 1000 | 215 (167-332) | 0 (0-0) |
| 05-dual-write | outbox-and-inbox | yes | 1000 | 0 (0-0) | 0 (0-0) |
| 06-webhooks | apply-every-event | no | 2573 | 760 (720-801) | 1,307,500 (1,180,000-1,440,000) |
| 06-webhooks | dedup-and-state-machine | yes | 2573 | 0 (0-0) | 0 (0-0) |
| 07-refunds | sum-then-insert | no | 400 | 20 (19-20) | 17,700 (16,300-19,000) |
| 07-refunds | locked-running-total | yes | 400 | 0 (0-0) | 0 (0-0) |
| 08-rounding | commission-double | no | 5000000 | 2,716 (2,716-2,716) | 2,716 (2,716-2,716) |
| 08-rounding | commission-decimal | yes | 5000000 | 0 (0-0) | 0 (0-0) |
| 08-rounding | instalments-round-each | no | 999998 | 666,665 (666,665-666,665) | 666,665 (666,665-666,665) |
| 08-rounding | instalments-allocate-remainder | yes | 999998 | 0 (0-0) | 0 (0-0) |
| 09-reconciliation | naive-pipeline | no | 1047 | 55 (49-62) | 1,387,500 (1,225,000-1,550,000) |
| 09-reconciliation | protected-pipeline | yes | 1000 | 3 (2-9) | 75,000 (50,000-225,000) |
