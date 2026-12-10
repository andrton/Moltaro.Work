# Documentation

The documents of Moltaro.Work, in the order to read them:

1. [README.md](../README.md): what the library is and why, how mature it is, the install,
   the quick start, the shapes, the samples and the figures.
2. [The guide](guide.md): what each database needs, the options and their defaults,
   enqueueing, the handler's rules, deployment, the log lines, the metrics and every limitation.
3. [The three shapes](explanations/shapes.md): what an item of each shape means, what a
   second enqueue does and what remains after success.
4. [How an item is claimed, leased and fenced](explanations/claim-lease-fence.md).
5. [How a worker wakes without polling](explanations/waking.md).
6. [How a handler's writes commit with its item](explanations/handler-transaction.md): one
   transaction for the handler's writes and the outcome of its attempt.
7. [How a worker runs a batch](explanations/batches.md): one claim, one call of a batch
   handler per lane and one fenced command for the outcomes of its items, and how a batch
   enqueue writes many items in one command.
8. [How the library is built](explanations/architecture.md): the packages and what each
   depends on.
9. [Storage](storage.md): the provider contract, what the schemas of PostgreSQL, SQL Server
   and MySQL mean, and what each database needs.
10. [The concept](concept.md): where the library comes from, its shapes and rules, providers,
    decisions D1–D18, non-goals and quality bar. It is the authority for what the library
    guarantees.

Each explanation is also a self-contained HTML page, which GitHub Pages serves and which opens
from disk in a browser; its Markdown form links it. The pages of the shapes, of claims, of
waking, of the handler's transaction and of batches are animated, and that of how the library is
built shows its figure. GitHub itself shows an HTML file as its source.

[`images/`](images) holds the pictures that the documents show.

[`work/`](work/README.md) holds the maintainers' working documents: the development process,
branches and releases, exceptions to the rules and open questions. Nothing in it is needed to
use the library. How every document changes is in [`AGENTS.md`](../AGENTS.md#documentation).
