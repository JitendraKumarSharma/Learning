# Order orchestration with AI agents (.NET 10, C#, Ollama)

Ask a question or order something in plain English. Local AI agents decide what to do, look facts up with
RAG search, and place the order through services that validate everything.

## Run
Needs the .NET 10 SDK and [Ollama](https://ollama.com). The only NuGet package is Microsoft.Data.Sqlite.

    ollama pull llama3.2:3b
    ollama pull nomic-embed-text

    dotnet run --project src/Shop.Api --urls http://localhost:5080   # web page and API, see src/Shop.Api/requests.http
    dotnet run --project src/Shop.Console                            # interactive
    dotnet run --project tests/Shop.Tests                            # tests; do not need Ollama

Change the model under `Ollama` in `src/Shop.Api/appsettings.json`, or with `OLLAMA_CHAT_MODEL` for the console.
The chat model must support tool calling. On a CPU a reply takes roughly 5 to 60 seconds; the first is the slowest.

## How it works

    message + conversation
      -> Supervisor   1. fills in references ("make it 2") from the conversation
                      2. plans: which agents, each with its part of the message
           |- Knowledge agent -> search_knowledge   RAG over products and policies  \  run in
           |- Inventory agent -> check_stock        live stock                      /  parallel
           |- Order agent     -> search_catalog, place_order   after the others, with their findings
      -> answer, or a draft that waits for "yes"

    without any message
      -> Restock agent   notices low stock, checks sales, proposes a purchase -> a person approves
      -> Email worker    sends confirmations that failed earlier

| Feature | How |
|---|---|
| Planning | The model splits a message into steps; JSON-schema output keeps the plan valid |
| Tool use | Each agent loops over "choose a tool, read the result, choose again" |
| Parallel agents | Steps that only read run together (`Agents:MaxParallelAgents`) |
| Handover | An agent can pass work to a colleague with `hand_over`; not in circles |
| Memory | The last 3 turns of the conversation, kept across restarts |
| Self-check | Figures that are not in the tool results are sent back to the agent once, then replaced by the source text |
| Human approval | Interpreted orders and restock proposals wait for a person |
| Recovery | Every step is saved. After a crash the run continues, and cannot order twice |
| Autonomy | The restock agent and the email worker start by themselves |

On a CPU, Ollama usually computes one model call at a time, so parallel agents mainly overlap their waiting and tool
work. With a GPU, or `OLLAMA_NUM_PARALLEL` set to 2 and enough memory, the model calls overlap too.

**RAG.** Product descriptions and the sections of `src/Shop.Agents/knowledge/*.md` are embedded with
`nomic-embed-text` on first use and kept in memory. Add a `## ` section or a file there to teach the agents more.
Prices and stock are not indexed; they are read live. The policies and descriptions included are sample content.

**The model never has the last word on an order.**
- An order is placed at once only if the customer's own words state exactly those items ("order 2 abc and 3 xyz").
  Anything interpreted becomes a draft. "Yes" and "no" to a draft are handled without the model.
- OrderService still checks products, quantities and stock. The email address comes from the request, not the model.
- Stock figures and order results reach the customer word for word. Answers from the Knowledge agent are written by
  the model from the search results, so check important ones against the sources shown.

## Try each feature
Use the web page and open "What the agents did" under a reply.

| Feature | Try |
|---|---|
| Planning, parallel agents | `how many laptops do you have, how long is delivery, and order 1 abc` |
| RAG | `can I send an item back?` |
| Memory, approval | `I need a portable computer for college`, then `make it 2 instead`, then `yes` |
| Partly available | `order 1 laptop and 1 pqr` |
| Recovery | Send a message, stop the app while the agents work, start it again and reload the page |
| Autonomy | Wait about a minute: `pqr` has no stock, so a restock proposal appears |

Data is kept in the `shop-data` folder of the app. Delete that folder, with the app stopped, to start again with the
sample stock. Only one process can use a data folder at a time.

## API
| Request | Purpose |
|---|---|
| `POST /api/agent/chat` | Send a message and wait for the reply. Pass back `conversationId` to continue |
| `POST /api/agent/runs`, `GET /api/agent/runs/{id}` | Send a message, then follow the agents while they work |
| `GET /api/agent/conversations/{id}` | The conversation so far |
| `GET /api/restock`, `POST /api/restock/{id}/approve` or `/reject` | Restock proposals |
| `POST /api/orders/prompt` | The original fixed sequence; works without Ollama |

## Projects
| Project | Responsibility |
|---|---|
| Shop.Agents | Supervisor, specialists, background agents, Ollama client and RAG knowledge base |
| Shop.Storage | SQLite database: orders, stock changes, conversations and unfinished work |
| Shop.Products | ProductService and temporary product data |
| Shop.Inventory | InventoryService and temporary stock data |
| Shop.Orders | PromptParser and OrderService (validates and places orders) |
| Shop.Notifications | Email |
| Shop.Api / Shop.Console | Entry points |

## Sample data
| Product | Price (INR) | Stock |
|---|---|---|
| abc | 100 | 10 |
| xyz | 250 | 5 |
| pqr | 75 | 0 |
| lmn | 40 | discontinued |
| laptop | 55000 | 3 |
| wireless mouse | 799 | 50 |

## Email
All settings are in one file, `src/Shop.Notifications/emailsettings.json`, used by the API and the console.
`Address` is both the sender and the SMTP login. The password is never stored in the project; set it once:

    dotnet user-secrets set "Email:Password" "<app password>" --id order-orchestration

On a server, use the `Email__Password` environment variable instead. Set `SmtpHost` to `""` to write each mail as an
`.eml` file in `outbox/` instead of sending it. The sender uses port 587 with TLS (STARTTLS).

## Orders placed without confirmation
`order 2 abc and 3 xyz`, `buy abc x 2`, `abc with quantity 2`, `two units of abc, please`: every item with its name
and a quantity. This is what the rule-based `PromptParser` reads; the agents handle everything else.

## Before production
Authentication first: anyone who can reach the app can approve restocking, and whoever knows a conversation id can read
it. The customer's email should then come from the signed-in user. Also a database server with row versioning if more
than one process must sell the same stock, a vector database such as pgvector for a large catalogue, and a mail library
such as MailKit.
