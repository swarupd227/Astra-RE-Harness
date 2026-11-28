These rules say how a legacy Java routine becomes a Java 21 / Spring Boot 3 service. They hold for every Java routine,
whatever the archetype: keep the archetype's structure (controller · service · repository · exception handler · tests),
renamed from its reference resource to this routine's domain.

**Behaviour first.** The signed spec's invariants, side effects and edge cases are the behaviour to keep — every branch,
every message, every value that changes. The Java-version sections (`deprecated_api_usages`, `removed_api_usages`,
`jakarta_namespace_migrations`, `spring_boot_upgrades`, `library_major_bumps`) say which APIs to replace; they never
change behaviour. SME answers to open questions are decisions: follow them exactly (an answer saying "use BigDecimal"
or "expose as a REST endpoint" is binding).

**Where the operation lives.**
- The routine's business logic goes into a `@Service` method with the same name and the same order of checks
  (`withdraw` stays `withdraw`; `if (amt <= 0) … else if (amt <= bal) … else …` keeps that order and those outcomes).
- Instance state the routine reads or changes (a field such as `bal`, an account, a counter) is persisted through the
  `@Repository` on `JdbcTemplate`: one table in `schema.sql` with the fields the spec names, every value bound with `?`.
  A change and the read it depends on run in one `@Transactional` service method.
- Static helpers and utility classes become plain Spring beans or private methods — no static mutable state.

**When the spec has no `http_contracts`.** The routine becomes one REST operation of its resource:
- A command (changes state) is `POST /<resources>/{id}/<operation>`, a query is `GET /<resources>/{id}` (or
  `/<resources>/{id}/<operation>`), with the routine's inputs as a request record (`@RequestBody`) or path/query
  parameters, validated with Bean Validation where the spec states a rule.
- Each outcome the source distinguished is its own response: success is 200 with a JSON body holding the values the
  routine printed or returned (e.g. `{"withdrawn": 50.00, "balance": 450.00}`); a rejected input (the source's
  "Invalid amount") is 422 with `{"error": "Invalid amount"}`; a business refusal (the source's "Insufficient balance")
  is 409 (or 422 when the spec calls it a validation rule) with its message; a missing entity is 404. Keep the legacy
  message text exactly — callers and tests compare it.
- Console output (`System.out.println`) becomes the response body (and, if the spec wants a trace, an SLF4J log line) —
  never `System.out` in the service. Console input (`Scanner`, `BufferedReader` on `System.in`) becomes request input;
  a menu loop in `main` becomes one endpoint per menu choice, each a thin call to the service.

**Java semantics.**
- Money and balances are `BigDecimal` (scale 2, `RoundingMode.HALF_EVEN` unless the spec says otherwise) when the SME
  answered so or the spec flags floating-point risk; otherwise keep `double` and say why in a comment.
- `null` checks, `Optional`, and exceptions keep their meaning: a method that returned `null` for "not found" becomes
  `Optional` in the repository and a 404 at the edge; a checked exception the caller handled becomes a typed exception
  mapped in the `@RestControllerAdvice`.
- Collections keep their order and uniqueness (`List`, `LinkedHashMap`, `Set`) as the source used them; arrays become
  `List` unless the spec relies on fixed length.
- `javax.*` becomes `jakarta.*`; removed or deprecated APIs are replaced as the spec's Java-version sections say.

**Tests.** Every outcome gets a MockMvc test asserting the status and the body fields that matter (the legacy message
text included); every repository method gets a `@JdbcTest` on the embedded H2 database built from `schema.sql`; each
invariant gets a plain unit test of the service. Keep the archetype's test classes and count, renamed to this
routine's resource; every test cites the claim it checks with `@SpecClaim`.
