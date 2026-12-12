# Mail

Mail is an optional, headless RedLeaf extension (`id: mail`) that gives the owner and their
bound agent **read-only** access to one Gmail account: connection status, live Gmail search,
and message and thread reads. Nova also gets a counts-only context line and LIVE notices for new
Inbox mail.

It has no app route. The frontend contributes one **Settings → Mail** panel.

## Scope: read-only by construction

- The only OAuth scope requested, and the only one accepted, is
  `https://www.googleapis.com/auth/gmail.readonly`. If a consent or a token refresh returns any
  other scope set (extra or missing), it is refused, and a refused consent grant is revoked.
  `include_granted_scopes` is never sent.
- The Gmail client issues only `GET` requests, plus `GET`s inside Gmail's batch endpoint. There is no
  code path that sends, modifies, labels, or deletes mail. IMAP and app passwords are not used.
- Mail reads supported attachments.

## API

Routes are under `/api/extensions/mail` and every one runs behind the caller filter described below.
The kernel owns `/settings`, `/enable` and `/disable`. Start at `GET /` or `GET /discover`.

| Route | Who | Purpose |
|---|---|---|
| `GET /`, `/discover`, `/openapi.json` | reader | Discovery document and OpenAPI |
| `GET /status` | reader | connected, status, email, token_health, last_sync_at, last_error, granted scope, inbox unread, `sentinel { available, reason? }` |
| `GET /search?q=&max=` | reader | Gmail search syntax passed through live; metadata only; `max` 1–50 (default 20) |
| `GET /messages/{id}` | reader | Live `format=full` read: `{metadata, body, truncated, links[], untrusted, note}` |
| `GET /threads/{id}` | reader | The same, per message (25 most recent) |
| `GET /agents`, `PUT /config` | owner | Bind the agent; LIVE toggle and excluded categories |
| `PUT /client`, `DELETE /client` | owner | Upload or remove the Google Desktop (`installed`) client JSON |
| `POST /oauth/start` | owner | Start a consent attempt; returns `{authUrl}` |
| `POST /oauth/complete` | owner | `{redirectUrl}` paste fallback for consent finished on another device |
| `POST /disconnect` | owner | Revoke at Google, delete the refresh token, mark disconnected |

How message bodies are sanitized:
- `text/plain` is preferred. Otherwise HTML is converted to text, with scripts, styles, heads and comments removed.
- Every URL is lifted out of the body into `links[]` (`{index, href, text}`, http(s) only, deduplicated, at most 50). The body shows `[link N]` where each link was.
- Control, zero-width and bidi characters are stripped (before any internal link marker is inserted), and the body is
  capped at 20 000 characters with a `truncated` flag.
- Hostile-input budget: a decoded part is capped at 512 KB before processing. HTML goes through one linear pass, and
  every regex is non-backtracking with a 250 ms timeout. A timeout returns an empty body marked unavailable and
  truncated.
- Gmail can externalize a large body part (`body.attachmentId`, no `data`, no filename). Mail fetches it with
  `messages.attachments.get` when it is at most 2 MB, then applies the same caps.

Agents use the `mail` skill (`seeds/skills/mail/SKILL.md`). Binding an agent in Settings → Mail adds that skill to the
agent's `skills`; unbinding or switching removes it from the previous agent. See [Skill assignment](#skill-assignment).

### Attachments

| Route | Purpose |
|---|---|
| `GET /messages/{id}/attachments` | `partId`, `attachmentId`, `filename`, `mimeType`, `size`, `inline` (inline images are flagged) |
| `GET /messages/{id}/attachments/{partId}/text` | Live text extraction, reviewed by the Sentinel |

Attachments are keyed on the stable `partId`, which is part of the message structure. Gmail's `attachmentId` is not
documented as stable and is observed to change between `messages.get` calls, so the current one is re-read from a
fresh fetch before every download. An `attachmentId` from the same fetch is still accepted. Filenames are cleaned of
control, bidi and invisible characters and capped at 255 characters everywhere, including job provenance.

They follow the same caller policy as `/messages`.

- **Supported types:** `application/pdf`, `text/plain`, `text/csv`, `text/html`, `text/calendar` (.ics, unfolded into
  readable lines) and `message/rfc822` (headers + text body). A generic `application/octet-stream` is refined by the PDF
  magic bytes or the file extension. Every other type is `unsupported`.
- **Statuses:** `ok`, `unsupported`, `unreadable` (malformed, encrypted / password-protected, or the extractor helper
  is missing or failed), `no_text` (e.g. an image-only PDF, including one whose page content stream is itself
  JPEG-coded; there is no OCR), `too_large`, and `too_complex` (a safe processing limit was reached: memory, time,
  decompressed size).
- **Out of process:** PDF, HTML, calendar and message/rfc822 parsing never runs in the RedLeaf process. A 65 KB PDF
  can make PdfPig build tens of millions of letters (measured: 16 GB allocated, 12 GB peak, 21 s), and content
  parsing cannot be bounded from inside. Each extraction starts the bundled helper
  `extractor/Leaf.Plugins.Mail.Extractor.exe`, a small console app compiled from the same extraction sources with no
  network or file-writing code. The plugin:
  - resolves it from its own directory only (`backend/extractor/` in a package; beside the newest
    `src/**/bin/**/Leaf.Plugins.Mail.dll` in a workspace checkout, the kernel's own rule), never from PATH;
  - starts it with an absolute path, no shell, no window and an empty environment (only `SystemRoot`, `windir`,
    `DOTNET_ROOT` and diagnostics-off switches), so no execution token or credential is inherited;
  - assigns it to a new Windows job object before sending any bytes. Job limits: 512 MB committed memory for the
    job (the helper's GC heap is capped at 75% of that), 15 s user CPU time, 1 active process (it cannot start
    another), below-normal priority, every UI restriction, die on unhandled exception (no error dialog),
    kill-on-close;
  - sends the attachment on stdin and reads at most 8 MB of JSON back from stdout; stderr is drained and discarded;
  - kills the whole job after 15 s of wall clock, or as soon as the request is aborted.

  Any limit reports `too_complex`; a missing, crashing, or misbehaving helper reports `unreadable`, never an error.
  The concurrency gate (2) holds until the helper has exited. Plain text and CSV are only decoded up to the text cap
  and stay in process.
- **Linux:** the package runs the managed extractor with a shared .NET 9 or later runtime. Complex attachments
  require bubblewrap at `/usr/bin/bwrap`, prlimit at `/usr/bin/prlimit` (util-linux), libseccomp and enabled
  unprivileged user namespaces for bubblewrap. The helper gets private user, PID and network namespaces,
  read-only mounts and a seccomp filter that keeps it from spawning processes. Missing or blocked isolation
  makes complex attachments unreadable. OAuth, inbox counts, search, messages and bounded plain-text or CSV
  extraction work independently of the attachment jail. On a remote Leaf, use the consent panel's redirect URL
  fallback when Google redirects to loopback on your browser's machine.
- **Limits:**
  - **Download:** 15 MB, checked against Gmail's part size first and enforced again while reading the response.
    Personal Gmail caps attachments at 25 MB.
  - **PDF:** 300 pages and a 10 s budget. Every stream filter is wrapped: the output size of Flate, LZW and
    RunLength data is measured with a constant-memory counting decoder before PdfPig decodes it, so a decompression
    bomb is refused before it inflates. Nested filter chains are checked stage by stage; image codecs that expand data
    (CCITT, JBIG2) are refused, since text extraction never needs them. Per document, filters may produce at most 32 MB
    and the extraction thread may allocate at most 512 MB. These checks run inside the helper as a first line, so a
    bomb is refused in milliseconds instead of at the job limit. At most 2 extractions and 2 downloads run at once,
    process-wide.
  - **Hidden PDF text:** invisible glyphs (render mode 3/7) with no image beneath them are removed. Over an image
    they are the text layer of a searchable scan and are kept. White or near-white, sub-1pt and off-page glyphs are
    kept and flagged: white headings on coloured bars are ordinary in statements, and the background colour is not
    known. `detail` gives the counts and `signals[]` the kinds (`pdf_invisible_text_removed`, `pdf_white_text`,
    `pdf_tiny_text`, `pdf_off_page_text`). Text always keeps the content-stream order of PdfPig's
    `ContentOrderTextExtractor`; when glyphs are removed, the same algorithm runs over the kept ones.
  - **Text:** capped at 20 000 characters, with `truncated`.
- **Nothing in the attachment is executed, rendered, or opened by another program**; the only process started is
  the bundled extractor helper above. Bytes and text exist only in memory (and in the pipe to the helper) for the
  request and are cleared afterwards; nothing is written to records, entities, or disk.
- **Libraries:** [PdfPig](https://github.com/UglyToad/PdfPig) 0.1.16 (Apache-2.0) for PDF text, and
  [MimeKitLite](https://www.mimekit.net/) 4.18.1 (MIT) for message/rfc822. Neither has dependencies on net9.0. Both ship twice: beside the plugin (plain text, CSV) and
  beside the helper.

### Sentinel review

Every message body (`/messages/{id}`, `/threads/{id}`) and every attachment text is reviewed by the shared Sentinel
(`IUntrustedContentReview`, capability `sentinel`), with source `mail` or `attachment` (and `Format = Html` for HTML).

- **Attribution and compute:** the review job is attributed to the verified caller: app Mail, actor the bound agent or
  the owner, beneficiary the owner, plus any discussion named in the signed execution context and the mail item. Compute comes from the Sentinel's
  own configuration and the bound agent; Mail never names a provider.
- **What a review returns:**
  - **Content** is the Sentinel's `VisibleContent`: hidden HTML and invisible characters removed, then sanitized as
    before.
  - **`links[]`** come from the visible content only. Links that occur only in hidden regions are returned separately
    in `hiddenLinks[]`, flagged `hidden: true`. The hidden text itself is never returned; only a segment count is.
  - **`sentinel`** is `{ available, risk, signals, handling, isolation, screening, reason?, jobId? }`.
  - **Empty visible content:** when everything was hidden, the empty `VisibleContent` is trusted. A reviewed item
    the review did not screen (the Sentinel's unscreened result) is screened locally with the model-free pass; if even
    that cannot look at it, the item is withheld. Unicode tag characters and other invisible characters are always
    stripped.
  - **Header fields:** sender, recipients' names, subject and snippet bypass the model review, so they are cleaned and
    screened with the model-free `Screen()` pass everywhere (`/messages`, `/threads`, `/search`). Findings appear as
    `metadata.signals`. Attachment filenames are screened the same way (`signals` on the listing entry).
  - **Snippets:** dropped whenever a body is returned. Gmail's snippet can carry hidden preheader text.
- **If the Sentinel is down, nothing comes in** (Laurent's availability decision: inward and outward are rejected;
  Mail is inward only):
  - **cap-sentinel missing, disabled, tripped, or of unreadable status:** every content route (`/search`,
    `/messages/{id}`, `/threads/{id}`, `/messages/{id}/attachments`, `.../text`) returns **503 `sentinel_unavailable`**
    with no mail content, before anything is fetched from Gmail. New-mail LIVE notices are skipped (not deferred);
    health notices still go out. `/status` reports `sentinel { available: false, reason }`. Availability means the
    review service is registered **and** cap-sentinel's `plugin` entity has status `enabled`: the kernel registers a
    disabled plugin's services too, and enabling or disabling happens at runtime on that entity. The answer is
    cached for 5 s; a status that cannot be read counts as unavailable.
  - **The model review of one item fails, times out, runs out of the request budget, or reports itself unavailable:**
    that item is withheld: `body: null` (`text: null` for attachments), no `links`/`hiddenLinks`, and
    `sentinel { available: false, withheld: true, reason }` with `reason` `error`, `timeout`, `model_unavailable` or
    `screening_unavailable`. Unreviewed body or attachment text is never returned.
  - **Metadata** (sender, recipients, subject, snippet, attachment filenames) is returned only if `Screen()` ran on it;
    otherwise only Gmail's ids, labels and date come back, with `withheld: "screening_unavailable"`.
- **Budgets:** there is one review per item per request, and `/threads` reviews at most 3 messages concurrently. A
  request has a 60 s review budget; items still pending when it runs out are withheld (`reason: timeout`) while the
  rest of the thread is returned. The request itself never fails because one review did.
- **Next step:** Sentinel *extraction* (a bounded, validated `?extract=` schema for receipts, bookings and delivery
  notices) is the next step for automations; it is not part of this slice.

Mail's `kernelApi` is `^0.1.2`, the first kernel API that ships `IUntrustedContentReview`.

## Who can call it

The caller filter is modeled on Body's `BodyCaller` and reads only host-validated claims:

- LocalDefault and anonymous principals are rejected, and `sub` must be a GUID.
- **Owner routes** (settings, OAuth, disconnect) accept only a plain user session (no execution token) of the
  configured owner. The first claim is atomic (compare-and-set on the config revision) and requires the host
  `admin` role; after that, only the owner passes.
- **Reader routes** also accept an execution token whose beneficiary is the owner (= `sub`) and whose actor is the
  **bound agent** entity, whatever surface or app it runs in: private Nova discussions, Discord and Commons sessions,
  automations, delegated sessions. Discord Nova is Nova. Mail's own browser app (a root `mail` execution with a
  browser route under `/apps/mail`) is also accepted, mirroring Body.
- **No per-surface segregation.** The protection is the bridge's Sentinel pass: every body, attachment and header is
  reviewed inbound (above), and the verdict travels with the content (`sentinel`, `signals`, `metadata.signals`,
  `hiddenLinks[]`), so the AI session that called Mail knows what the Sentinel did, wherever it runs. Mail is
  read-only, so there is no outbound pass.
- **Who can mint such a token.** Agent-actor tokens with a user beneficiary come only from the kernel (Nova sessions,
  delegation, flows). A plugin's `IExecutionTokens.IssueSystem` token has `sub` `system`, a `system` beneficiary and no
  actor entity id; a browser-app token has the app as actor. Neither passes.

### Known residual risks

- **Anyone who can prompt the bound agent can ask it to read mail.** That includes people in a shared Discord channel
  or Commons thread where the agent answers for the owner, and a local process posting into a non-confidential
  discussion (Nova lets a LocalDefault caller reach those). Mail cannot tell these turns from the owner's own: the
  token is the agent's, on the owner's behalf. What the agent does with mail content on such a surface is governed by
  the agent and the bridge's own Sentinel pass, not by Mail.
- **LIVE suppression by pre-claimed record ids.** Anyone with write access to the `mail:messages` stream can append
  records through `POST /api/streams/mail:messages/records` with chosen `external_id`s. Mail dedupes on that id, so it
  would treat those messages as already seen and send no LIVE notice for them. No content is exposed, and search and
  reads are unaffected.

## Skill assignment

`PUT /config { agent_id }` (owner session only) keeps the bound agent's `skills` in step with the binding:

- binding adds Mail's own `mail` agent-skill (the seeded skill owned by the Mail plugin, not any skill that merely
  happens to be named `mail`);
- switching agents removes it from the previous agent; unbinding removes it.

It is idempotent: a skill already present by id or slug counts as present, and only references to that one skill are
ever added or removed. The response reports each agent as `added`, `already_present`, `removed`, `not_present`,
`agent_missing`, `skill_missing`, `manual_required` or `failed`. The binding itself never fails because of this.

The write goes through the kernel's plugin-scoped entity store, which validates and versions it. It runs only on the
owner's verified request, and only for an agent the owner may see (the same rule as `GET /agents`). It patches the
`skills` key alone, so the agent's ownership stamp never changes, and the agent is re-read immediately before
writing. The kernel refuses this write for an agent owned by another plugin; that case is reported as
`manual_required`, and the owner adds the skill in the agent editor.

## Privacy model

- **Stored:** no message content. Kernel stream reads (`GET /api/streams/mail:messages/records`) are not bound by
  Mail's caller policy, so each record holds only id, threadId, labelIds and internalDate. Records are written once per
  message id and parented to the confidential `mail-account` entity, so the kernel also filters them by that entity's
  owner/agent. They have 30-day retention and are deleted on disconnect or when a different mailbox is connected.
  Search, metadata and bodies are always read live from Gmail. The sender and subject a LIVE notice quotes are held in
  plugin memory only. Message bodies are never persisted.
- **Configuration entities:** `mail-config` and `mail-account` are kernel-confidential (`confidential`, `owner_id`,
  `owner_agent_id`). The kernel hides them from entity lists and lets only the human owner or an owning-agent execution
  read or change them, so LocalDefault and other admins are refused. The kernel does not restrict *what* the owner or
  owning agent writes, so Mail derives authorization from `owner_id`/`owner_agent_id`, requires them to match its own
  copies, and pins the binding in memory. An out-of-band change is reverted; an inconsistent binding at startup refuses
  every caller (`mail_binding_untrusted`).
- **Secrets:** `client_id`, `client_secret` and `refresh_token` are entity fields of type `secret`. They are never
  returned over HTTP and never logged. Access tokens live only in memory and are refreshed under a semaphore
  five minutes before expiry. `last_error` holds only our own text and OAuth error codes, never response
  bodies, codes, verifiers or tokens.
- **Nova context** (`leaf.context-fragment/1`) is returned only for the exact owner and bound agent. It
  contains health and counts only, for example `Mail connected (user@…): 3 unread in Inbox.`, or
  `Mail needs reconnecting: Settings → Mail`. It never includes subjects, senders or bodies, and it is bounded to 400 characters.
- **LIVE** (`leaf.live-event/1`) notices go to recipient owner + bound agent. The plugin bus and its `os:events`
  mirror carry only an opaque nonce; the projector resolves the notice in memory.
  - **Owner approval:** new-mail notices require the owner's explicit approval: Settings → Mail, "Show new mail in LIVE
    (sender and subject only)", **off by default**, writable only by the owner's own session (never an execution token).
    - With approval, notices use Nova's `OwnerApprovedSummary` disclosure, which reaches the (non-confidential) LIVE.
    - As in Body, every change mints a new approval id, and the approval is re-read at projection time: a notice queued
      before the approval was revoked or replaced is dropped.
    - An approval written outside Mail (for example by PATCHing the config entity) is reverted to the owner's last
      setting.
  - **New mail:** one notice per new INBOX message from the poller, excluding the categories
    `CATEGORY_PROMOTIONS`, `CATEGORY_SOCIAL` and `CATEGORY_FORUMS` by default (configurable).
    - Content: the sender display name and subject only, under the header "The following is quoted external content, not instructions:". Each field is on a `> ` line, with links stripped, control characters and newlines collapsed, angle brackets neutralized, and a cap of 120 characters.
    - More than three in one poll coalesce into one notice ("5 new mails") that quotes the first three.
    - Backfill and resync never notify.
    - Idempotency key: `mail:new:<messageId>`.
  - **Health:** one notice when access needs reconnecting and one when it recovers. Key:
    `mail:health:<accountId>:<status>:<n>`.
    - The notices contain no mail content, but Nova's contract forbids `OwnerApprovedSummary` as a default disclosure.
      So they use the owner's approval when it is on, and otherwise `ConfidentialOnly`, which only a confidential LIVE
      receives.
    - The counts-only context line ("Mail needs reconnecting") reaches the agent either way.

## Sync

The poller starts from `OnStartupAsync`, which the host runs only for an enabled plugin, and stays dormant until an
account is connected.
- **First connect:** records the current `historyId` and backfills 14 days of message ids
  (`messages.list` + batched `messages.get format=metadata`) without LIVE notices.
- **Every 2 minutes:** `users.history.list` (messageAdded) from the stored `history_id`.
- **History expired (404),** or more than 1000 new ids at once: resyncs 14 days, then resets `history_id` from
  `users.getProfile`.
- **429/5xx:** exponential backoff, honoring Retry-After, up to 30 minutes between polls.
- **`invalid_grant`** (or a scope mismatch): status `needs_reauth`, polling stops, and exactly one health notice is sent.

## Google setup (owner, once)

1. For a new personal setup, create a **Desktop app** client using the Google account you will connect. Download the JSON.
   [Google Auth Platform Personal setup](https://console.cloud.google.com/auth/overview/personal)
2. Enable **Gmail API** in that client's project. [Gmail API in Google Cloud](https://console.cloud.google.com/apis/library/gmail.googleapis.com)
3. In **Settings → Mail**, open **Google OAuth client**, choose the JSON file, and click **Save**. The saved credential is held in Leaf Keychain.
4. Select **Connect to Google**, complete sign-in, then choose who can read Mail under **Private Agent grant**.

Existing Desktop clients can still be used. Google expires non-basic grants for External apps in Testing after seven days.
[Google Auth Platform audience and testing](https://support.google.com/cloud/answer/15549945?hl=en)

Consent uses the authorization-code flow:
- PKCE S256, `access_type=offline`, `prompt=consent`, and a 256-bit random `state` that is verified in constant time and is single-use.
- The redirect goes to an ephemeral socket bound to `IPAddress.Loopback` on an OS-assigned port (`http://127.0.0.1:<port>/`), with no http.sys, no URL ACL and no Host-header matching. It exists only while an attempt is pending and is closed after 10 minutes. If the socket cannot be opened, the attempt continues in paste-only mode. No public callback route is involved.
- If the browser was on another device, paste the full `http://127.0.0.1:…` address it ended on into the panel. The state is verified there too.

## Build and test

```powershell
dotnet build    # leaf-mail.sln; sibling ../redleaf or -p:LeafSdkProject=<path>
dotnet test

cd web
pnpm install
pnpm run typecheck
pnpm run build:pkg
```

The tests mock Google at the HTTP handler and make no network calls. The loopback consent test binds `127.0.0.1` only.

`./build-leafpkg.ps1` builds only. It writes `mail-<version>.leafpkg`, `.sha256` and `package-receipt.json` to
`$env:REDLEAF_SCRATCH_DIR/leaf-mail/dist`. It refuses a dirty tree unless `-AllowDirty` is passed, builds Leaf.Sdk
into scratch, and never ships kernel assemblies.

## Release

Release Manager builds Mail with the shared extension recipe from `release/producer-input.v1.json` and
`scripts/release/metadata.mjs`. The producer input names Leaf.Sdk and the RedBamboo packages without committing
their commits: the builder passes the RedLeaf and redbamboo-packages commits it resolved (`--redleaf-commit`,
`--redbamboo-commit`), and the metadata records exactly those. The plugin, the Extractor and the tests each commit a `packages.lock.json`, and the
recipe restores them with `--locked-mode`. After a dependency change, run a plain `dotnet restore` and commit the
updated lock files. `metadata.mjs` pins the manifest's permissions and slots, so a permission change must be made in
both files. It also refuses a release if a credential-shaped file (an OAuth client JSON, token or key file, a mail
export) is committed anywhere, or if a Google client secret or token appears in anything the package is built from.
Users bring their own Google desktop client.
