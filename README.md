# review-queue

The things background tools leave for you, or for an assistant's next session, to look at and clear: one JSON file,
read and written from the command line.

```
review-queue add ev question --field "title=Wed 25 Nov: work plan says office, no Travel block"
review-queue list
## ev (1)
   (question) Raise each question, then mark it done.
  [67a99c5e] 2026-11-18  question         Wed 25 Nov: work plan says office, no Travel block
review-queue done 67a99c5e
```

It's the command line for background-tools-lib's **ReviewQueue**, which .NET tools write to directly (a `[review]`
section in their settings). With this, anything else can too: a script in Python, PowerShell or a shell, a hook, or
you at a terminal. Every write takes a lock between processes and replaces the file whole, so two writers at the same
moment never lose an item and a reader never sees half a file.

Windows (x64). Built in .NET 11 with Native AOT: no runtime to install.

## Install

1. Download `review-queue-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/review-queue/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\review-queue`.
3. Run `review-queue config`, and set `[review] file` in the file it names.

## Commands

```
review-queue add SOURCE TYPE     add an item; the same one twice is kept once. Prints its id
    --field KEY=VALUE            a text field (repeatable)
    --fields JSON                fields as a JSON object (- reads it from standard input)
review-queue replace SOURCE      a source's items are its current state: drop them, add these. Prints their ids
    --items JSON                 a JSON list of objects, each with a type (- for standard input; [] clears it)
review-queue update SOURCE       set fields on the source's items that match. Prints how many
    --match JSON --set JSON      both JSON objects
review-queue list                the items by source, oldest first, with what to do with each ([guide]),
                                 how many are older than stale_days, and [show]'s notes
    --source S                   only this source's
    --json                       as JSON, each with a "guide" field
review-queue done ID|SOURCE...   remove items by id, or all of a source's; names any that matched nothing
    --older-than DAYS            and those added more than DAYS ago: needs --source S (that source's)
                                 or --all-sources (every source's), so old items waiting on a person aren't
                                 cleared by accident
review-queue config              create the settings file (if missing) and say where it is
```

**Exit codes:** 0 done; 1 failed (or `done` found none of what it was given); 2 settings or arguments. From a script, pass fields as JSON on standard input
(`--fields -`): no quoting to get wrong, and any characters survive.

## The file

```json
{"items": [{"id": "67a99c5e", "source": "ev", "type": "question", "added": "2026-11-18T10:00:00", "title": "..."}]}
```

- **An item's id** is the first 8 hex characters of the SHA-256 of its fields (all but `id` and `added`) as Python's
  `json.dumps(fields, sort_keys=True)` writes them, so the same item gets the same id whichever program wrote it.
- **`source`** is the tool (or part of one) that raised it; **`type`** what kind of item it is; anything else is the
  writer's own (`title` is what `list` shows). `id`, `source`, `type` and `added` are the queue's: a field can't use them.
- **Written as Python's `json.dumps(data, indent=2, ensure_ascii=False)` on Windows:** UTF-8 with no byte order mark,
  CRLF line ends. A file that isn't JSON is renamed `{name}.broken-{time}` beside it, for a person to look at, and the
  queue starts empty.
- **The lock** is a named mutex, `Local\{lock}`. Python's win-background `exclusive(name)` takes the same one.

## Settings

`%APPDATA%\review-queue\config.toml` by default (`--config` or `REVIEW_QUEUE_CONFIG` for another).

```toml
base = "base-config.toml"         # optional: settings shared with other tools ([review] can come from it)

[review]
file = "%LOCALAPPDATA%/my-tools/review.json"   # the queue; relative to this file, with ~ and %VARIABLES%
lock = "my-tools-review"          # optional: the writers' lock (default: from the folder's name, as ReviewQueue does)

stale_days = 14                   # list: a source's items older than this are counted as probably stale

[show]                            # optional: notes list adds after an item's title, for fields it has
dictation = "{count} dictation candidate(s)"   # {count}: a list's size; {value}: the field as text
summary_needed = "summary not drafted yet"     # shown when the field is there and not empty, false or 0

[guide]                           # optional: what to do with an item, shown by list
"preps/prep" = "Say which preps are ready; once read, remove the [DRAFT] marker, then done."
ev = "Raise each question, then mark it done."   # a source's guide covers any type without its own
```

The file is read strictly: an unknown setting, or one of the wrong type, is an error that names it. With `base`, the
base's `[paths]` are variables for this file's paths, and its `[review]` fills in this file's (which must be there, even
empty). The loader is background-tools-lib's `PyCompat.BaseSettings`.

## Building

You need the .NET 11 SDK (`global.json` pins the feature band). Native AOT publishing also needs the Visual Studio C++
build tools. The shared libraries are a sibling checkout of
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib):

```
dotnet test -c Release
dotnet publish src/ReviewQueueTool.Console -c Release -r win-x64 -o publish
```

A tag `v*` builds, tests and publishes a release on GitHub Actions, with SHA-256 checksums and a provenance
attestation, against the background-tools-lib commit pinned in `.github/workflows/release.yml`. Since 0.2.1, a queue
file that can't be replaced (antivirus or OneDrive holding it) fails naming the file, after about 5.5 seconds of
retries, rather than with .NET's bare "Access to the path is denied". **0.2.2** is built on background-tools-lib
c2a7606 (time-awake settling, StartDetached, AccessRefusals, the test temp space's end-of-run wait); the queue itself
is unchanged.
