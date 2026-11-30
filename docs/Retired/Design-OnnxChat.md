# Design: ONNX GenAI Chat Provider and Provider-Specific Endpoint Editing

Status: **Retired** — implemented, and the current design is merged into [Design-Ai.md](../Design-Ai.md) §4.1 (ONNX GenAI chat provider) and §5 (endpoint editing). Kept for history only.
Former status: **Implemented** — all plan steps 1–7 done; verified with `microsoft/Phi-3.5-mini-instruct-onnx` (`cpu-int4-awq-block-128-acc-level-4`) on the CPU.
Scope: `AiNET`, `TapeWinNET` (ProviderManagerWindow), `AiNET.Tests`, `TapeWinNET.Tests`

---

## 1. Motivation

- AiNET's `OnnxProvider` supports **embeddings only** (BERT-style `model.onnx` + `vocab.txt`, mean pooling). `CreateChatClient` always returns `null`.
- Local chat currently requires a server (Ollama, OVMS, LM Studio, …). A fully **in-process** chat option enables offline/air-gapped use of TapeWin's help assistant (RAG mode) without any server.
- ONNX chat models (e.g. `microsoft/Phi-3.5-mini-instruct-onnx`) are distributed for **ONNX Runtime GenAI** as a **folder** (`genai_config.json`, `tokenizer.json`, `*.onnx`, `*.onnx.data`, …), not a single file.
- The Manage AI Providers dialog edits endpoints with a one-line `AskDialog` pre-filled with `file:///` or `http://`. This is error-prone for file-based providers and unusable for folder-based ones.

Hence two features, the second being a prerequisite for comfortable use of the first:

| # | Feature | Area |
|---|---------|------|
| A | Provider-specific endpoint editing (URL / file / folder) | AiNET descriptor + TapeWinNET UI |
| B | ONNX GenAI chat provider | AiNET |

---

## 2. Feature A — Provider-specific endpoint editing

### 2.1 Descriptor metadata (AiNET, UI-agnostic)

Extend `AiProviderDescriptor` with optional, plain-data hints (no WPF dependency):

```csharp
/// How a provider's endpoint is entered and validated.
public enum AiEndpointKind
{
	Url,     // http(s):// — default; one-line input
	File,    // file:/// to a single file — file picker
	Folder,  // file:/// to a directory — folder picker
}

public sealed record AiProviderDescriptor(
	…existing members…,
	AiEndpointKind EndpointKind   = AiEndpointKind.Url,
	string?        EndpointHint   = null,   // e.g. "Folder containing genai_config.json"
	string?        EndpointFilter = null);  // file-dialog filter, e.g. "ONNX model (*.onnx)|*.onnx"
```

- Defaults keep every existing provider unchanged (`Url`, no hint).
- `OnnxProvider`: `File`, hint "BERT-style embedding model (vocab.txt alongside)", filter `*.onnx`.
- `OnnxGenAiProvider` (Feature B): `Folder`, hint "Folder containing genai_config.json".
- Descriptor JSON round-trip (`DescriptorRoundTripTests`) must cover the new members; old JSON without them deserializes to defaults.

### 2.2 Endpoint editor dispatch (TapeWinNET)

Introduce a small helper `EndpointEditor` (TapeWinNET, next to `ProviderManagerWindow`) used by **both** the Edit and the Add flows:

```csharp
internal static class EndpointEditor
{
	/// Returns the new endpoint, or null if cancelled/invalid (warning already shown).
	public static Uri? Edit(Window owner, string title, AiProviderDescriptor? descriptor,
							string displayName, Uri? current, bool isBuiltIn);

	// Pure, unit-tested conversion
	internal static bool TryBuildEndpoint(AiEndpointKind kind, string? input, out Uri? endpoint);
}
```

| `EndpointKind` | UI | Result |
|---|---|---|
| `Url` (fallback) | existing `AskDialog`, pre-filled with current or `http://` | `Uri.TryCreate(Absolute)` |
| `File` | `Microsoft.Win32.OpenFileDialog` (filter from descriptor, initial dir from current) | `new Uri(path)` → `file:///…` |
| `Folder` | `Microsoft.Win32.OpenFolderDialog` (.NET 8 WPF) | `new Uri(path)` → `file:///…` |

- Prompt/title include `EndpointHint` when present.
- `Url` input must be an absolute `http(s)://` address with a host (rejects e.g. `localhost:11434`, which `Uri` would parse with scheme "localhost"). `File`/`Folder` accept a fully qualified local or UNC path (quotes stripped) or a `file://` URI; existence is left to `ProbeAsync`.
- Lookup by kind for the Add flow: `IAiProviderRegistry.DescriptorFor(AiProviderKind)`.
- A secondary "Enter address manually…" path is not required initially; pickers already accept pasted paths.
- Fixes the current Add-flow defect that always pre-fills `http://`, even for ONNX.
- Optional validation after picking: call the provider's `ProbeAsync` and show the result in `StatusLine` (no blocking).

### 2.3 Tests

- `AiNET.Tests`: descriptor defaults, ONNX descriptors' `EndpointKind`, JSON round-trip.
- `TapeWinNET.Tests`: `EndpointEditor` path→URI conversion and URL validation via a testable pure function (`TryBuildEndpoint(kind, input, out Uri)`); dialogs themselves are not unit-tested.

---

## 3. Feature B — ONNX GenAI chat provider

### 3.1 Package

- Add `Microsoft.ML.OnnxRuntimeGenAI` (CPU) to **AiNET** only.
- GPU variants (`.DirectML`, `.Cuda`) are mutually exclusive alternatives; selectable later via a build property, CPU by default.
- Packaging: model files are **not** shipped; the user points to a downloaded folder.

**Spike result (step 3):**

- The CPU package does **not** bundle its own ORT: it depends on `Microsoft.ML.OnnxRuntime` and binds to the same `onnxruntime.dll`. There is a single ORT native runtime per process, so there is no conflict, only a version constraint.
- Version pairing (minimum ORT per GenAI release): 0.17.1 → 1.30.0, 0.18.0/0.19.0 → 1.31.0, 0.20.0 → 1.32.0. **Pinned 0.19.0**, which works with the existing ORT 1.31.1 pin in AiNET, HelpNET and HelpIndexBuilder. Moving to GenAI 0.20+ requires bumping ORT to 1.32.0 in all three projects together (otherwise NU1605 downgrade errors).
- Footprint (win-x64): `onnxruntime-genai.dll` 9.3 MB + managed wrapper 0.1 MB; `onnxruntime.dll` (16.5 MB) was already shipped. Non-RID builds carry all RIDs' natives, as ORT already did.
- Guard: `AiNET.Tests.OnnxRuntimeCoexistenceTests` initializes ORT, then GenAI, and expects GenAI's own "config not found" error rather than a native load failure.

### 3.2 New provider kind

- `AiProviderKind.OnnxGenAi`, registered in `AiProviderCatalog`.
- Descriptor: `Capabilities = Chat`, `EndpointKind = Folder`, local (no API key). `DefaultEndpoint = OnnxGenAiProvider.DefaultModelsRoot` (`%USERPROFILE%\ONNX\Models`; originally planned as `null`). It need not exist: the probe then just reports it as unhealthy.
- Separate from `OnnxProvider` (embeddings) — different runtime, model format and endpoint kind. Keeping them apart keeps each simple and lets a user configure both (chat via GenAI, embeddings via bundled ONNX).
- **Entry identity (resolved):** `AiProviderEntry.Identity` and `ProviderManagerWindow.IsCurrentEntry` share `AiProviderEntry.EndpointIdentity(Uri)`. Network endpoints compare on scheme+host+port. `file://` endpoints compare on the full local path, case-insensitively and ignoring a trailing separator. Several model folders can therefore coexist, and `OnnxGenAi` is one of the kinds in the TapeWin manager's **Add...** list.
- **Models root:** the endpoint may be a single model folder or a folder of model folders. `OnnxGenAiModelInfo.TryFindModels` returns the folder itself when it is a model. Otherwise it returns its valid immediate subfolders, sorted by name; non-GenAI subfolders such as an embedding model are skipped. The probe reports their names as chat models, so the manager's existing **Chat model** box offers them (enabled when there is more than one). `CreateChatClient` picks the subfolder named by `ChatModelId` (case-insensitively), falling back to the first. A single model folder is always used as is. The client reports the folder name as its model id.
- **Hosts without a use for embeddings-only providers:** `AiProviderCatalog.CreateDefault(AiCapabilities required)` builds a filtered catalog. TapeWinNET uses `CreateDefault(AiCapabilities.Chat)` throughout (`AppAiSessionHost.CreateCatalog`), because Help's semantic search uses its own shipped embedder (`HelpEmbeddingModelLoader`, which already logs its load outcome to the log pane once). The ONNX embeddings provider is therefore neither listed, discovered nor restored there. The manager also hides built-in registry entries whose kind is not in the host's catalog, since they could be neither used nor removed.

### 3.3 `ProbeAsync`

- Endpoint must be a `file://` URI to a directory: a model folder or a models root (§3.2).
- Healthy when the directory, or at least one immediate subfolder, contains `genai_config.json` (and at least one `*.onnx`).
- Does **not** load the model (multi-GB); reports the model folder name(s) as the discovered chat models; latency = file checks only.
- `new OnnxGenAiProvider(validateLoad: true)` performs a full model + tokenizer load for diagnostics (a constructor parameter rather than a config option, since probes receive no `AiProviderConfig`). The catalog registers the default (`false`).
- `genai_config.json` is parsed for `model.type` (template fallback) and `model.context_length` (token cap); see `OnnxGenAiModelInfo`.

### 3.4 `OnnxGenAiChatClient : IChatClient`

- Lazily creates `Model` + `Tokenizer` on first request (thread-safe `Lazy`), disposed with the client.
- **Prompt formatting:** use the model's chat template when available (`Tokenizer.ApplyChatTemplate` in recent GenAI versions); fallback to a built-in Phi-3 template (`<|system|>…<|end|><|user|>…<|end|><|assistant|>`) selectable by `Options["ChatTemplate"]`.
- `GetResponseAsync`: run the generator loop on a background thread, decode, return a `ChatResponse`.
- `GetStreamingResponseAsync`: yield decoded tokens via `TokenizerStream` as `ChatResponseUpdate`s.
- Maps `ChatOptions`: `MaxOutputTokens` → `max_length` (prompt + output), `Temperature`, `TopP`, `TopK` → search options; `do_sample` when temperature > 0.
- Honors `CancellationToken` between tokens.
- Serializes generation (one generator at a time per model) via `SemaphoreSlim`; GenAI models are memory-heavy.
- Tool/function calling: not supported (capability not advertised).

**As implemented** (`OnnxGenAiChatClient`, pure helpers in `OnnxGenAiPromptFormatter`):

- `CreateChatClient` is cheap: it validates the folder and returns a client; `Model`/`Tokenizer` load on the first request **under the generation gate** (instead of a `Lazy`), so load, generation and disposal never overlap. `IsModelLoaded` reports the state (used by the HelpPane note).
- **Templates** (`Options["ChatTemplate"]`): `auto` (default) tries the model's template via `Tokenizer.ApplyChatTemplate` and falls back to a built-in one by `model.type` (`qwen*` → ChatML, otherwise Phi-3), caching the fallback; `model` forces the model template; `phi3` / `chatml` force a built-in one. Tool messages and empty system messages are dropped. For Phi-3.5 the model template and the built-in Phi-3 format produce identical prompts.
- **Token budget — memory finding:** GenAI reserves the KV cache for the full `max_length`, and model configs commonly declare the whole context window (Phi-3.5: `max_length` = 131072, i.e. tens of GB). The client therefore **always** sets `max_length` = prompt + output, capped by `Options["MaxLength"]` (default 8192) and the model's `context_length`. Output defaults to `Options["MaxOutputTokens"]` (default 1024) unless `ChatOptions.MaxOutputTokens` is set. A prompt at or above the cap fails with an `InvalidOperationException` naming the option.
- **Search options:** `Temperature` 0 → `do_sample=false` (greedy); > 0 → `do_sample=true` + `temperature`. `TopP`/`TopK` only when > 0. Unset values keep the `genai_config.json` defaults.
- **Streaming:** a long-running producer task runs the generator loop and pushes decoded pieces through an unbounded `Channel<string>`; EOS tokens (from `Tokenizer.GetEosTokenIds`) are not emitted, and leading whitespace of the reply (SentencePiece's word-start space) is trimmed. The final update carries `FinishReason` (`Stop` on EOS, `Length` at the budget) and `UsageContent` (prompt/output token counts). `GetResponseAsync` aggregates the stream.
- **Cancellation** is checked between tokens; the client stays usable afterwards.
- **Dispose** cancels any running generation and releases the native model once the gate is free; later requests throw `ObjectDisposedException`.
- **Tools:** `ChatOptions.Tools` are ignored, so `FclAiTranslator` gets plain-text answers (its tool-support detection then treats the model as tool-less or validates the text output as usual).
- Performance on an Intel Core Ultra 9 285K: model load ≈ 1–2 s (warm file cache), short replies in well under a second, ≈ 3 GB RAM.

### 3.5 Session / help integration

- No HelpNET changes: a chat-capable `IAiSession` already yields **Rag** mode; embeddings still come from the bundled ONNX model (see Design-TapeWinHelp "Embedding model rule").
- First request may take seconds (model load). The HelpPane already shows a busy state; add a one-time "Loading local model…" sub-log via the existing session info channel.
  - Implemented in `HelpPaneViewModel.ExecuteAsk`: when the session's chat client resolves to an `OnnxGenAiChatClient` (`GetService<OnnxGenAiChatClient>()`) whose `IsModelLoaded` is `false`, a "Loading the local AI model — the first answer may take a while…" `SessionInfo` message follows "… is preparing an answer…".
- RAG prompts (excerpts + at most one full topic) stay well below the default 8192-token cap.

### 3.6 Tests

- `AiNET.Tests.OnnxGenAiProviderTests` (always run): probe on temp dirs (missing folder, missing `genai_config.json`, healthy), non-file URI rejected, descriptor values.
- `AiNET.Tests.OnnxGenAiIntegrationTests` (`[SkippableFact]`): real model folder from `ONNX_GENAI_MODEL_PATH`; "Reply with exactly the word: pong" non-empty response; streaming yields ≥1 update; cancellation stops generation.
- Prompt-template formatting unit tests (pure function).

**As implemented:** `OnnxGenAiProviderTests` (descriptor, catalog incl. the chat-only filter, probe incl. invalid JSON / no `*.onnx`, models root listing / selection, option parsing, lazy client, dispose, null embedder), `OnnxGenAiPromptFormatterTests` (templates, JSON, token budget, search options), `OnnxGenAiIntegrationTests` (probe of the model folder and of its parent as a models root, pong, system prompt, streaming, `MaxOutputTokens` → `Length`, cancellation then reuse, built-in Phi-3 template, dispose during generation), `AiProviderEntryIdentityTests` (network vs. file endpoint identity, two model folders in the registry). The integration suite shares one loaded model via a class fixture.

> **Test pitfall:** never create and dispose an `OgaHandle` in a test. Its `Dispose` calls `OgaShutdown`, which tears down GenAI's process-wide state, and integration tests running in parallel then crash natively in `OgaCreateGenerator`.

### 3.7 Getting a test model

The integration tests and manual testing use `microsoft/Phi-3.5-mini-instruct-onnx`, folder `cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4` (≈ 2.8 GB):

```powershell
# Either with the Hugging Face CLI …
pip install -U "huggingface_hub[cli]"
huggingface-cli download microsoft/Phi-3.5-mini-instruct-onnx `
	--include "cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4/*" --local-dir $env:USERPROFILE\ONNX\Models\phi35
# (the model folder is then ...\phi35\cpu_and_mobile\cpu-int4-awq-block-128-acc-level-4)

# … or file by file with curl (add --ssl-revoke-best-effort if schannel reports CRYPT_E_REVOCATION_OFFLINE)
$base = "https://huggingface.co/microsoft/Phi-3.5-mini-instruct-onnx/resolve/main/cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4"
# files: config.json, genai_config.json, special_tokens_map.json, tokenizer.json, tokenizer_config.json,
#        phi-3.5-mini-instruct-cpu-int4-awq-block-128-acc-level-4.onnx (+ .onnx.data, 2.7 GB)
# e.g.: curl.exe -L --ssl-revoke-best-effort -o <folder>\genai_config.json "$base/genai_config.json"

# Run the integration tests against it
$env:ONNX_GENAI_MODEL_PATH = "$env:USERPROFILE\ONNX\Models\phi-3.5-mini-instruct-cpu-int4"
dotnet test AiNET.Tests --filter FullyQualifiedName~OnnxGenAi
```

Without `ONNX_GENAI_MODEL_PATH`, the test fixture falls back to the latest-version valid `phi-<version>…` model folder under `%USERPROFILE%\ONNX\Models` (e.g. `phi-4-mini-instruct` over `phi-3.5-mini-instruct-cpu-int4`), so the tests also run from Test Explorer. The "phi-" pick is a test convention only. In production the same folder is the provider's default models root, and the user picks among all its models in the **Chat model** box.

Other GenAI CPU models (e.g. Qwen2.5 Instruct ONNX builds) work the same way; set `ChatTemplate=chatml` if their own template is not understood by GenAI.

---

## 4. Plan

| Step | Work | Depends on |
|------|------|------------|
| 1 | `AiEndpointKind`, `EndpointHint`, `EndpointFilter` on descriptor; ONNX embedding descriptor uses `File`; tests | — |
| 2 | `EndpointEditor` with URL/File/Folder dispatch; wire Edit **and** Add flows in `ProviderManagerWindow`; tests for pure conversion | 1 |
| 3 | Spike: add `Microsoft.ML.OnnxRuntimeGenAI`, verify coexistence with ORT 1.31.1 and packaging size | — |
| 4 | `AiProviderKind.OnnxGenAi`, descriptor, catalog registration, `ProbeAsync`; unit tests | 1, 3 |
| 5 | `OnnxGenAiChatClient` (non-streaming, streaming, options, cancellation, template) | 4 |
| 6 | Integration tests (skippable) with Phi-3.5-mini-instruct ONNX | 5 |
| 7 | Docs: Design-Ai.md (provider table, endpoint kinds), Design-TapeWinHelp.md (offline RAG), user help topic on configuring local models; packaging notes | 2, 5 |

Steps 1–2 are independently shippable and improve the existing ONNX embeddings UX.

---

## 5. Risks and open questions

- **Native runtime conflicts** between GenAI's bundled ORT and `Microsoft.ML.OnnxRuntime` 1.31.1 → spike first (step 3); fallback: align versions or isolate GenAI in its own assembly loaded on demand.
- **Memory/latency**: a 4-bit 3.8B model needs ~3 GB RAM and loads in seconds; generation on CPU is ~5–20 tokens/s. Acceptable for help RAG answers; document it. **Found:** leaving GenAI's `max_length` at the config default reserves the KV cache for the whole context window; mitigated by the per-request cap (§3.4).
- **Chat templates** differ between model families; template API availability depends on GenAI version.
- **Hardware variants** (CPU/DirectML/CUDA) need separate model folders and packages; start with CPU only.
- Should the bundled help ever ship a small chat model? Out of scope; user-supplied folder only (by default discovered under `%USERPROFILE%\ONNX\Models`).
