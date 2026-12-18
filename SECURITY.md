# Scope and release checks

Reflex is an HTTP experiment for a controlled local environment. Keep it on loopback. Use an upstream you control and an operator-owned working directory. The experimental proxy provides admission decisions. Your application remains responsible for authentication, authorisation, content validation and safe retries.

## What to check before a run

- The listener accepts localhost and 127.0.0.1 host names. Any local process can contact it. Keep trusted ingress off on shared hosts. Do not point it at privileged services. Configure an origin that cannot route back to Reflex.
- Only use test data during initial discovery. Inventory, policies and console output include route names. Ordinary slugs may contain private information. Query strings, raw IPs, visit values and bodies are excluded from the inventory. The upstream still receives application requests, including their credentials. Keep these files out of source control and clear them when finished.
- Protect `reflex.db` and its directory like the inventory. The database includes route names and, for cookie or trusted ingress grouping, SHA-256 visit digests so a visit retains one vote across restarts. These are linkable and low-entropy inputs can be guessed. Use random short-lived identifiers. Checkpoints persist independently of the seven-day history. Retire old state directories when decommissioning an application.
- Paths are heuristics. Reflex preserves case, ignores a trailing slash and groups decimal IDs, standard dashed GUIDs and some hex strings. Other unusual segments get a short hash. Distinct operations can collapse and related slugs can remain separate. Compare the inventory with the application's routing table. Similar paths and response types can suggest shared work without proving it. Review every proposed set of sibling pages or assets before sharing a concurrency or rate budget.
- Discovery retains up to 512 routes, eight groups each and 100 samples per group. Oversized or ambiguous paths can miss endpoint checks. IP and global limits still apply. Review the untracked count. High-cardinality traffic can crowd out useful examples. Review separate representative windows before enabling.
- A 2xx response can still be undesirable. A burst with any failed completion stays out of both estimates. A wholly successful burst still provides no evidence of intent. The first sample can be biased. Live enforcement does not retrain the policy.
- Operation-specific failure blocks are opt-in. New proposals include site-wide probe blocks. Review them before approval, especially behind shared IPs. For enabled rules the database also stores salted digests of IPs and route scopes with expiry times. Treat these as pseudonymous data. Expired entries are ignored on restore. Old checkpoints can still contain them. Check client address attribution and preview the effect on shared addresses.
- Rate limits are local to a process. Fixed windows allow bursts near boundaries. Shared IPs can group unrelated clients. Preview cannot simulate all subsequent retries or measure customer intent. Rate and concurrency refusals include a one-second retry hint. Temporary blocks report remaining seconds. A client should retry only where appropriate for that operation.
- The proxy forwards to a fixed origin, strips common forwarding and internal labels, and sets the origin Host. It does not rewrite redirects, cookie domains or absolute links. HTTP upgrades and CONNECT are unsupported. The host limits simultaneous connections to 256 and uses a 60-second forwarding inactivity timeout. Learning and preview still apply these host restrictions.
- Review logs and sample policies before sharing. Report concerns privately to the maintainer with synthetic reproductions. Keep customer records, cookies and private deployment details out of public issues.

## Protect the approved baseline

Keep a separately controlled copy of the approved policy digest. [Lockdown](docs/guide.md#lockdown) requires that digest and explicit enforcement. It cannot protect against a party controlling both the process environment and the file. A digest cannot establish that the original calibration traffic was legitimate. Review evidence outside the proxy, especially release assignments, before accepting a change.

## Before publishing a revision

From a clean checkout run the README checks and `dotnet list Reflex.slnx package --vulnerable --include-transitive`. Check the runtime embedded in the native binary separately. Rebuild for runtime fixes. Review tracked files and Git history for secrets. Check the third-party notices in `fixtures`. A successful synthetic replay establishes only the tested behaviour.
