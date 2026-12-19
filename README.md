# Settle

Split settlement, payouts and a provider-agnostic **double-entry ledger** for marketplaces and platforms. Amounts are Coin `Money`, records are stored through Bedrock, and payout account details live in Keep.

**The ledger provider is an interface only, with an in-memory double for development and tests.** Card payments have a Stripe adapter (see Card payments below). Outside the Development environment the in-memory doubles are refused unless you opt in.

Use it when money comes in once and has to go to several parties (the seller, the platform fee), and you need a trustworthy record of who is owed what.

## Install

```bash
dotnet add package Abderrelmsd.Settle
```

## Quick start

```csharp
services.AddCoin(); services.AddKeep(); services.AddSettleBedrockData();
services.AddSettle();
services.AddSingleton<ISettlementProvider, MyProviderAdapter>();       // or AddSettleInMemoryProvider() for development and tests

await parties.RegisterAsync("seller-1", "Alice's Shop", "EUR");          // creates the provider account and the ledger payable account
await settlement.SettleAsync(new SettlementRequest
{
    Reference = orderId, Payment = new Money(100m, "EUR"),
    Legs = [new("platform", SplitKind.Percent, 10), new("seller-1", SplitKind.Remainder)],      // exact to the cent
});

var dest = await destinations.RegisterAsync("seller-1", "iban", "Main account", iban);          // details go to Keep, not Settle's tables
await payouts.RequestAsync(new PayoutRequest { Reference = "po-1", PartyId = "seller-1", Amount = new Money(60m, "EUR"), DestinationId = dest.Id });
// provider webhook -> payouts.MarkPaidAsync("po-1")  or  payouts.MarkFailedAsync("po-1", reason)
var rec = await reconciliation.ReconcilePartyAsync("seller-1");                                // ledger balance vs provider balance
```

## The ledger

The ledger belongs to Settle, not to the payment provider. It is a double-entry model: accounts are typed Asset, Liability, Revenue, Expense or Equity, and each transaction is a set of entries that balance. Each currency balances on its own within a transaction, and there is no implicit currency conversion.

- **Immutable.** Transactions and entries are never updated or deleted, enforced by database triggers (in `GenerateSchemaScript`) and by an EF interceptor. To correct something you post a **reversal** (`reversal:{reference}`), which can happen once and cannot itself be reversed.
- **Idempotent by reference** for postings, settlements, payouts and provider calls. Reusing a reference for something different is an error.
- **Chart of accounts by convention:** `platform:clearing:CUR` (funds held at the provider), `platform:fees:CUR` (revenue), `payouts:pending:CUR` (funds in transit), and `party:{id}:payable:CUR`.

## Splitting a payment

Legs are **fixed**, **percent** or **remainder**. Amounts are allocated with the largest-remainder method, so no cent is created or lost. Booking is Dr clearing, Cr fees and party payables; the platform's fee is booked as revenue.

## Payouts

Reserve funds, call the provider, then mark paid or failed. The reservation moves the money from the party's payable to "pending".
- A payout can never take a payable below zero. That guard runs in the same unit of work as the reservation, on the same rows, and every account posting bumps a version used as a concurrency token, so racing reservations conflict and retry instead of overdrawing.
- **Failures are compensated, not distributed-transacted.** If the provider fails, the ledger posting is reversed. A failed settlement burns its reference (retry with a new one); a failed payout restores the reservation and becomes `Failed`.
- If the process crashes between steps, the payout stays `Requested` with funds reserved and `ResumeRequestedAsync` re-drives it idempotently.

## Payout secrets

Destination details (IBAN, wallet, token) are stored only in Keep, under `settle/{tenant}/{party}/dest/{id}`. Settle keeps just a reference. Providers read them with `RevealDestination` at the moment of use, as Settle's own Keep principal. Deleting a destination revokes the secret, and is refused while a payout is in progress.

## Provider contract

`ISettlementProvider` has four operations, all idempotent on a reference: `CreateAccount`, `RecordTransaction`, `InitiatePayout` and `GetLedgerBalance`. The provider is a synchronised counterparty, and `ReconcilePartyAsync` compares its balance with the ledger. `InMemorySettlementProvider` supports failure injection and balances for tests.

**Bring your own provider.** Settle ships no adapter for a real payment provider. You write the adapter for the provider you use, implement `ISettlementProvider`, and register it instead of `AddSettleInMemoryProvider`:

```csharp
services.AddSingleton<ISettlementProvider, MyProviderAdapter>();
```

**Prove it with the contract tests.** The `Abderrelmsd.Settle.Testing` package has the checks Settle relies on: repeating an account, transaction or payout with the same reference must not repeat its effect, a payment adds to the provider's balance, a refund and a payout subtract from it, and each currency has its own balance. Run it against the provider's sandbox from one test in your own test project (it does not depend on any test framework):

```csharp
[Fact]
public Task My_adapter_satisfies_the_Settle_contract() =>
    SettlementProviderContract.VerifyAsync(() => new MyProviderAdapter(sandboxClient), currency: "EUR", otherCurrency: "USD");
```

If anything fails, it throws a `ContractViolationException` listing every failed check. If your provider reports balances differently, convert them in the adapter, because reconciliation compares them with the ledger as they are.

**In-memory doubles outside Development.** `AddSettleInMemoryProvider()` and `AddSettleInMemoryCards()` move no real money. When the app runs in a host (ASP.NET Core or the generic host) whose environment is not `Development`, the first use of the in-memory double throws `InvalidOperationException`. This happens when the provider is first resolved, not at startup. To accept it on purpose (for example in a demo), set the option:

```csharp
services.AddSettle(o => o.AllowInMemoryProvider = true);
```

With no host (a plain `ServiceCollection`, as in unit tests), nothing is refused.

## Configuration

Section `Settle`.

| Option | Default | Meaning |
|---|---|---|
| `KeepPrincipal` | `settle` | Principal used to read payout secrets from Keep |
| `MaxPostAttempts` | `5` | Retries when concurrent postings conflict |
| `AllowInMemoryProvider` | `false` | Allow the in-memory provider and card doubles outside the Development environment (see [Provider contract](#provider-contract)) |

## Not included yet

Currency conversion between ledger currencies, batching multiple legs at the provider, dispute and chargeback flows. The no-overdraw guarantee relies on Postgres concurrency behaviour; EF InMemory does not enforce concurrency tokens, so it is untested here.

## Depends on

Coin, Keep, Bedrock.

## Card payments (0.2.0)

`ICardPayments` takes card payments for the platform and for merchants (businesses with their own provider account,
connected to the platform), with the card never reaching the platform (PCI SAQ A):

- merchants: `CreateMerchantAsync`, `MerchantOnboardingLinkAsync` (the provider's own onboarding pages), `GetMerchantAsync`;
- hosted checkout: pay an amount, or save a card for later (`CreateCheckoutAsync`, `GetCheckoutAsync`);
- merchant-initiated charges to a saved card (`ChargeSavedCardAsync`; a decline is a `Failed` payment, not an exception);
- card terminals: `StartTerminalPaymentAsync` sends the amount to a registered reader, `GetPaymentAsync` follows it,
  `CancelTerminalPaymentAsync` clears it; `GetReaderAsync` says whether the reader is online;
- refunds (`RefundAsync`) and signed webhooks (`ParseWebhook`).

Every request carries the platform's reference and is idempotent by it. On a merchant's account a platform fee can
be taken. Register `AddSettleStripeCards(o => { o.SecretKey = …; o.WebhookSecrets.Add(…); })` for Stripe (REST API,
no SDK; Connect Standard accounts, direct charges with an application fee, Checkout, Terminal server-driven
integration, webhook signatures checked with HMAC-SHA256 and a 5-minute tolerance), or `AddSettleInMemoryCards()`
for development and tests.
