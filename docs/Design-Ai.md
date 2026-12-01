# AiNET — AI Provider Library

> **Status:** Implemented and in use by `HelpNET` (RAG / semantic help) and `FclAiNET` (natural language → FCL), both hosted in TapeWinNET.
> **Related documents:** [Design-Help.md](Design-Help.md) (HelpNET engine), [Design-HelpContent.md](Design-HelpContent.md) (content and embeddings pipeline), [Design-TapeWinHelp.md](Design-TapeWinHelp.md) (WPF integration, including the app-side AI session host).
> **History:** This document replaces sections 2, 4 and 8 of the former monolithic `Design-Help.md` (archived in `docs/Retired/Design-Help-Monolith.md`). The ONNX GenAI chat provider and endpoint-editing design (formerly `Design-OnnxChat.md`, archived in `docs/Retired/`) is merged into §4.1 and §5.

---

## 1. Mission

`AiNET` is the single source of `IChatClient` and `IEmbeddingGenerator<string, Embedding<float>>` instances for the whole solution. It provides:

- **Pluggable providers:** local (Ollama, LM Studio, in-process ONNX embeddings and ONNX GenAI chat), LAN (OpenAI-compatible servers, OpenVINO Model Server) and cloud (OpenAI, Azure OpenAI, Anthropic).
- **A persistent provider registry:** user-editable list, enabled state, order, endpoint overrides and pinned models.
- **Discovery and probing:** parallel health checks, model listing, and auth-failure detection.
- **Credential storage:** keys are kept in Windows Credential Manager and never in JSON settings.
- **Host-driven interaction:** a small `IAiInteraction` callback lets each app (WPF or console) decide how to prompt.
- **A shared session:** `IAiSession` can swap its provider at runtime via `ReplaceProviderAsync` + `ProviderChanged`.

`AiNET` is a plain `net8.0` library (assembly name `ai`) and has no dependency on WPF or on TapeNET.

## 2. Project facts

| Item | Value |
|---|---|
| TFM | `net8.0`, `AllowUnsafeBlocks` (CsWin32 pointer signatures) |
| Packages | `Microsoft.Extensions.AI` / `.Abstractions` / `.OpenAI` 10.11.0, `Azure.AI.OpenAI` 2.1.0, `Anthropic.SDK` 5.10.0, `Microsoft.Extensions.Http` 8.*, `Microsoft.ML.OnnxRuntime` 1.31.1, `Microsoft.ML.OnnxRuntimeGenAI` 0.19.0 (CPU flavor by default; both via the repo-root `OnnxRuntime.targets`, see §4.1), `Microsoft.ML.Tokenizers` 2.0.1, `Microsoft.Windows.CsWin32` 0.3.367 (private) |
| Consumers | `HelpNET`, `FclAiNET`, `TapeWinNET`, `FclAiNET.Test` |
| Tests | `AiNET.Tests` (xUnit) |

### 2.1 Source layout

```
AiNET/
  AiProviderKind.cs              None, Ollama, LmStudio, Onnx, OpenAiCompatible, OpenAi, AzureOpenAi, Anthropic, Custom, Ovms, OnnxGenAi
  AiProviderLocation.cs          Local | LocalNetwork | Cloud (UI grouping only)
  AiCapabilities.cs              [Flags] Chat | Embeddings | Tools
  AiEndpointKind.cs              Url | File | Folder (host UI hint for endpoint entry)
  AiProviderDescriptor.cs        static provider metadata (record)
  AiProviderConfig.cs            descriptor + endpoint + key + model ids (record); NoAiProvider sentinel
  AiProviderProbeResult.cs       probe outcome (health, models, latency, IsAuthFailure)
  AiProviderPreferences.cs       persisted last-used selection (host stores it)
  AiProviderEntry.cs             registry row (record)
  IAiProviderRegistry.cs / AiProviderRegistry.cs
  IAiProvider.cs, IAiProviderCatalog.cs / AiProviderCatalog.cs
  IAiProviderDiscovery.cs / AiProviderDiscovery.cs / AiProviderDiscoveryOptions.cs
  IAiInteraction.cs
  IAiSession.cs / AiSession.cs
  AiSessionFactory.cs
  AiChatModelId.cs               chat model variant ids ("model [variant: description]") and stored-id matching
  IAiSecretStore.cs              + AiSecretKey, AiSecretStore.CreateDefault()
  CredentialManagerSecretStore.cs, InMemorySecretStore.cs, NativeMethods.txt
  LanHostsRegistry.cs            legacy lan-hosts.json, now only a migration source
  Providers/                     Ollama, LmStudio, Onnx (+ OnnxEmbeddingGenerator), OpenAiCompatible, Ovms,
								 OpenAi, AzureOpenAi, Anthropic,
								 OnnxGenAi (+ OnnxGenAiChatClient, OnnxGenAiPromptFormatter, OnnxGenAiModelInfo,
								 OnnxGenAiModelVariant, OnnxExecutionProviders)
  Internal/OpenAiModelProbe.cs   shared GET /v1/models probe (incl. HTTP 410 "retired" handling)
```

## 3. Core model

```csharp
public sealed record AiProviderDescriptor(
	AiProviderKind Kind, AiProviderLocation Location, string DisplayName,
	Uri? DefaultEndpoint, bool RequiresApiKey, AiCapabilities Capabilities,
	AiEndpointKind EndpointKind = AiEndpointKind.Url,   // how a host UI edits the endpoint
	string? EndpointHint = null,                        // e.g. "Folder containing genai_config.json"
	string? EndpointFilter = null);                     // file-dialog filter for File endpoints

public sealed record AiProviderConfig(
	AiProviderDescriptor Descriptor, Uri Endpoint, string? ApiKey,
	string? ChatModelId, string? EmbeddingModelId,
	IReadOnlyDictionary<string, string>? Options = null)
{
	public static readonly AiProviderConfig NoAiProvider;   // "none" sentinel
	public bool IsNone { get; }                              // Descriptor.Kind == None
}

public interface IAiProvider
{
	AiProviderDescriptor Descriptor { get; }
	Task<AiProviderProbeResult> ProbeAsync(Uri endpoint, string? apiKey, CancellationToken ct);
	IChatClient? CreateChatClient(AiProviderConfig config);
	IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(AiProviderConfig config);
}

public interface IAiSession : IAsyncDisposable
{
	AiProviderConfig Config { get; }
	AiCapabilities Capabilities { get; }
	IChatClient? ChatClient { get; }
	IEmbeddingGenerator<string, Embedding<float>>? EmbeddingGenerator { get; }
	Task ReplaceProviderAsync(AiProviderConfig config, CancellationToken ct);
	event EventHandler? ProviderChanged;
}
```

`AiProviderCatalog.CreateDefault()` registers every adapter in §4. `CreateDefault(AiCapabilities required)` registers only those offering all `required` capabilities. TapeWinNET uses `CreateDefault(AiCapabilities.Chat)`, so the embeddings-only ONNX provider is not offered there, because Help ships its own embedder. `Custom` is a reserved kind and has no adapter.

## 4. Provider adapters (as implemented)

| Adapter | Kind / location | Default endpoint | Chat | Embeddings | Notes |
|---|---|---|---|---|---|
| `OllamaProvider` | Ollama / Local | `http://localhost:11434` | ✓ | ✓ | Models via `/api/tags`. |
| `LmStudioProvider` | LmStudio / Local | `http://localhost:1234` | ✓ | ✓ | OpenAI-compatible `/v1/*`. The source comments still say "Phase 1 stub". The adapter works through the OpenAI-compatible base, but it has no dedicated tests. |
| `OnnxProvider` | Onnx / Local | `file:///…/model.onnx` | — | ✓ in-process | `BertTokenizer` from `vocab.txt` (or `Options["VocabPath"]`). Supports 2-D and 3-D outputs (3-D outputs are mean-pooled), with L2 normalization. `EndpointKind = File` (`*.onnx` filter). |
| `OnnxGenAiProvider` | OnnxGenAi / Local | `%USERPROFILE%\ONNX\Models` (`file:///…`) | ✓ in-process | — | ONNX Runtime GenAI on the CPU (e.g. Phi-3.5-mini-instruct int4), or on a GPU/NPU for models built for OpenVINO or CUDA. `EndpointKind = Folder`: a model folder, or a models root whose model subfolders are reported as chat models and selected by `ChatModelId`; multi-device models are listed once per device. The probe checks the folder layout and the execution provider only, and the model loads lazily on the first request. No tool calling (tools are ignored). `Options`: `ChatTemplate` (`auto`/`model`/`phi3`/`chatml`), `MaxLength` (prompt+output cap, default 8192; bounds the KV cache), `MaxOutputTokens` (default 1024), `CacheDir` (OpenVINO compiled-model cache). See §4.1. |
| `OpenAiCompatibleProvider` | OpenAiCompatible / LAN | user-supplied | ✓ | ✓ | Generic LAN gateway (vLLM, LocalAI, …). |
| `OvmsProvider` | Ovms / LAN | user-supplied | ✓ | ✓ | Subclass of the OpenAI-compatible adapter that routes to OVMS's `/v3` OpenAI API. |
| `OpenAiProvider` | OpenAi / Cloud | `https://api.openai.com` | ✓ | ✓ | Real `GET /v1/models` probe, so an invalid key is rejected up front. |
| `AzureOpenAiProvider` | AzureOpenAi / Cloud | — (resource URL) | ✓ | ✓ | `AzureOpenAIClient`. Deployment name = model id. `Options["azure.apiVersion"]` overrides the API version. |
| `AnthropicProvider` | Anthropic / Cloud | `https://api.anthropic.com` | ✓ | — | Anthropic has no embeddings API, so HelpNET uses the bundled ONNX embedder for retrieval. |

> **Removed:** the GitHub Models adapter was retired together with the service. A registry entry whose kind is no longer in the catalog remains visible and removable (`DescriptorFor` returns `null`), and the generic HTTP 410 handling in `OpenAiModelProbe` reports retirement cleanly.

### 4.1 ONNX GenAI chat provider

Runs a chat model in-process, with no server and no network: on the CPU, or on a GPU/NPU when the model was built for an ONNX Runtime execution provider (see *Hardware acceleration*). Together with Help's bundled ONNX embedder, this gives TapeWin a fully offline hybrid **Rag** mode (see [Design-TapeWinHelp.md](Design-TapeWinHelp.md)). It is kept separate from `OnnxProvider` (embeddings) because the runtime, model format and endpoint kind all differ.

**Runtime and packaging**

- The GenAI CPU package does not bundle its own ORT. It binds to the `onnxruntime.dll` from `Microsoft.ML.OnnxRuntime`, so there is one ORT native runtime per process and only a version constraint.
  - Minimum ORT per GenAI release: 0.17.1 → 1.30.0, 0.18.0/0.19.0 → 1.31.0, 0.20.0 → 1.32.0.
  - Moving to GenAI 0.20+ requires bumping ORT to 1.32.0 in AiNET, HelpNET and HelpIndexBuilder together; otherwise the build fails with NU1605 downgrade errors.
  - Guarded by `OnnxRuntimeCoexistenceTests`.
- Footprint (win-x64): `onnxruntime-genai.dll` (9.3 MB) plus the managed wrapper (0.1 MB). `onnxruntime.dll` was already shipped.
- CPU by default. GPU support is selected at build time, see *Hardware acceleration*.
- Model files are not shipped; the user downloads one (see below).

**Endpoint and probe**

- `OnnxGenAiModelInfo.TryFindModels` resolves the endpoint:
  - A folder holding `genai_config.json` is a model folder. If its config is broken, that error is reported rather than falling back to a models-root lookup.
  - Otherwise the folder's valid immediate subfolders (`genai_config.json` plus at least one `*.onnx`) are its models, sorted by name. Other subfolders, such as an embedding model, are skipped.
- `CreateChatClient` picks the model (variant, see *Hardware acceleration*) named by `ChatModelId` (case-insensitive) and falls back to the first. A single model folder is always used as is. The client reports the variant id (the folder name, plus a device suffix for multi-device models) as its model id.
- The probe checks the folder layout and that each model's execution provider is available; it lists one chat model per variant. Models whose provider is unavailable are skipped; if none is left, the probe is unhealthy with that provider's error. `new OnnxGenAiProvider(validateLoad: true)` also loads each variant and its tokenizer for diagnostics. It is a constructor parameter because probes receive no `AiProviderConfig`; the catalog registers the default (`false`).
- `genai_config.json` supplies `model.type` (template fallback) and `model.context_length` (token cap).

**Chat client (`OnnxGenAiChatClient`; pure helpers in `OnnxGenAiPromptFormatter`)**

- **Loading:** creating the client is cheap. `Model` and `Tokenizer` load on the first request under the generation gate (one generation at a time per client), so loading, generation and disposal never overlap. `IsModelLoaded` reports the state; the HelpPane uses it for its "Loading the local AI model…" note.
- **Templates** (`Options["ChatTemplate"]`):
  - `auto` (default) tries the model's own template via `Tokenizer.ApplyChatTemplate`. If that fails, it falls back to a built-in one by `model.type` (`qwen*` → ChatML, otherwise Phi-3) and caches the fallback.
  - `model` forces the model's template; `phi3` and `chatml` force a built-in one.
  - Tool messages and empty system messages are dropped.
- **Token budget (memory finding):** GenAI reserves the KV cache for the full `max_length`. Model configs often declare the whole context window (Phi-3.5: 131072, i.e. tens of GB). The client therefore always sets `max_length` = prompt + output, capped by `Options["MaxLength"]` (default 8192) and `context_length`.
  - Output defaults to `Options["MaxOutputTokens"]` (default 1024) unless `ChatOptions.MaxOutputTokens` is set.
  - A prompt at or above the cap fails with an `InvalidOperationException` naming the option.
  - Help's RAG prompts stay well below 8192.
- **Search options:** `Temperature` 0 → greedy (`do_sample=false`); `Temperature` > 0 → `do_sample=true` + `temperature`. `TopP` and `TopK` are applied only when > 0. Unset values keep the `genai_config.json` defaults.
- **Streaming:** a long-running producer runs the generator loop and passes decoded pieces through a `Channel<string>`.
  - EOS tokens are not emitted, and the reply's leading whitespace (SentencePiece's word-start space) is trimmed.
  - The final update carries `FinishReason` (`Stop` on EOS, `Length` at the budget) and `UsageContent`.
  - `GetResponseAsync` aggregates the stream.
- **Cancellation** is checked between tokens; the client stays usable afterwards. **Dispose** cancels a running generation and releases the native model once the gate is free; later requests throw `ObjectDisposedException`.
- **Tools:** `ChatOptions.Tools` are ignored, so `FclAiTranslator` treats the model as tool-less and validates its plain-text output.
- **Performance** (Intel Core Ultra 9 285K, Phi-3.5-mini int4): model load ≈ 1–2 s with a warm file cache; short replies in well under a second; ≈ 3 GB RAM.

**Hardware acceleration (`OnnxExecutionProviders`, `OnnxGenAiModelVariant`)**

- **The execution provider (EP) follows the model.** A GenAI model is built for one EP and declares it in `genai_config.json` (`model.decoder.session_options.provider_options`, read into `OnnxGenAiModelInfo.ExecutionProvider`/`DeviceType`; none = CPU). Models are not portable across EPs: a generic CPU model (GroupQueryAttention) loads on OpenVINO but produces garbage. Hence AiNET only makes the declared EP usable and lets the user pick the device.
- **Build switches** (`OnnxRuntime.targets` at the repo root, imported by AiNET, HelpNET, HelpIndexBuilder, AiNET.Tests and TapeWinNET; it owns all ORT package references and versions):

  | Property | Effect |
  |---|---|
  | `OnnxRuntimeFlavor=Cpu` (default) | `Microsoft.ML.OnnxRuntime` + `Microsoft.ML.OnnxRuntimeGenAI` |
  | `OnnxRuntimeFlavor=Cuda` | `Microsoft.ML.OnnxRuntime.Gpu` + `Microsoft.ML.OnnxRuntimeGenAI.Cuda` (the flavors are mutually exclusive). Needs CUDA 12 and cuDNN 9 on the machine; the native libraries add ~1 GB. |
  | `OnnxOpenVinoPlugin=true` | Adds `Intel.ML.OnnxRuntime.EP.OpenVINO` (plugin EP plus the OpenVINO runtime, ~215 MB) on top of either flavor. On for AiNET.Tests; opt-in for TapeWin (`packaging\build-packages.ps1 -OpenVino`). |

- **Availability** (`TryEnsureAvailable`): CPU always. OpenVINO: the plugin DLL is registered with ORT's process-wide environment (`OrtEnv.RegisterExecutionProviderLibrary`) once per process, on first use; GenAI shares that environment and so sees the plugin's devices. Without the plugin GenAI fails with "OpenVINO execution provider is not supported in this build", so AiNET reports a hint instead. CUDA: `onnxruntime_providers_cuda.dll` must be present (else a hint to build with `-p:OnnxRuntimeFlavor=Cuda`). Other EPs are left to GenAI.
- **Devices and variants:** OpenVINO devices come from `OrtEnv.GetEpDevices()` (`ov_device`, `FULL_DEVICE_NAME`, `DEVICE_TYPE`). Only devices of the model's declared class are offered (a GPU-compiled model fails on the NPU); a model with no device of its class is reported unhealthy (or skipped in a models root) with an error naming the class. Discrete GPUs come first: plain `GPU` means `GPU.0`, often the slower iGPU. A model with several devices yields one chat model per device, `"<model> [<device id>: <device name>]"`, e.g. `phi-3.5-mini-instruct-openvino-gpu [GPU.1: Intel(R) Arc(TM) Pro B60 Graphics (dGPU)]`, so the host's existing model selector doubles as a device selector (`Options` are not persisted by hosts). A model with one device (or a CPU/CUDA model) keeps its plain name. The id format and matching live in the generic `AiChatModelId` (`Format`, `GetModel`, `GetVariant`, `Match`). `Match` tries the exact id, then case-insensitive, then the same model and variant key (the device name may change with a driver), then the same model's first (preferred) id. `Select`, `AiSessionFactory` (build and `TryRestoreAsync`) and TapeWin's provider manager all use it, so a stored variant survives device changes, and a bare model name maps to the preferred device.
- **Loading** (`LoadModel`): `new Config(folder)`, then for OpenVINO only `device_type` (the variant's device) and `cache_dir` are overridden, so the model's own options (e.g. `enable_causallm`) stay in effect. The compiled-model cache defaults to `%LocalAppData%\AiNET\OpenVINO\cache` (`Options["CacheDir"]`; empty disables it). It costs a model-sized blob per model and device (~2 GB for Phi-3.5-mini).
- **Measurements** (Core Ultra 9 285K, Phi-3.5-mini int4, greedy):

  | Model / device | Load | Generation |
  |---|---|---|
  | CPU model, CPU | 1–2 s | ~21 tok/s |
  | OpenVINO model, iGPU (`GPU.0`) | 8 s | ~23 tok/s |
  | OpenVINO model, Arc Pro B60 (`GPU.1`) | 8 s cold, ~2 s cached | ~115 tok/s |

- The OpenVINO int4 quantization answers some prompts differently from the CPU model (e.g. "Reply with exactly the word: pong" → "Ping"), so the OpenVINO integration tests use a different check prompt.

**Getting a model** — the reference model is `microsoft/Phi-3.5-mini-instruct-onnx`, folder `cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4` (≈ 2.8 GB). Place it in its own subfolder of `%USERPROFILE%\ONNX\Models`:

```powershell
# Either with the Hugging Face CLI …
pip install -U "huggingface_hub[cli]"
huggingface-cli download microsoft/Phi-3.5-mini-instruct-onnx `
	--include "cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4/*" --local-dir $env:USERPROFILE\ONNX\Models\phi35
# (this nests the model in ...\phi35\cpu_and_mobile\cpu-int4-awq-block-128-acc-level-4; move it up one subfolder level below Models)

# … or file by file with curl (add --ssl-revoke-best-effort if schannel reports CRYPT_E_REVOCATION_OFFLINE)
$base = "https://huggingface.co/microsoft/Phi-3.5-mini-instruct-onnx/resolve/main/cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4"
# files: config.json, genai_config.json, special_tokens_map.json, tokenizer.json, tokenizer_config.json,
#        phi-3.5-mini-instruct-cpu-int4-awq-block-128-acc-level-4.onnx (+ .onnx.data, 2.7 GB)
# e.g.: curl.exe -L --ssl-revoke-best-effort -o <folder>\genai_config.json "$base/genai_config.json"

# Integration tests use ONNX_GENAI_MODEL_PATH, else the latest phi-<version> folder under %USERPROFILE%\ONNX\Models
$env:ONNX_GENAI_MODEL_PATH = "$env:USERPROFILE\ONNX\Models\phi-3.5-mini-instruct-cpu-int4"
dotnet test AiNET.Tests --filter FullyQualifiedName~OnnxGenAi
```

Other GenAI CPU models (e.g. Qwen2.5 Instruct ONNX builds) work the same way. Set `ChatTemplate=chatml` if GenAI does not understand their own template.

**Getting an OpenVINO model** — OpenVINO-built GenAI models are published through Foundry Local, whose catalog lists them only after the OpenVINO EP is registered. With Python 3 (tested with 3.14, `foundry-local-sdk` 2.5.0):

```powershell
python -m venv $env:TEMP\flvenv; & $env:TEMP\flvenv\Scripts\pip install foundry-local-sdk
@'
import os
from foundry_local_sdk import FoundryLocalManager, Configuration
FoundryLocalManager.initialize(Configuration(app_name="onnxdl", model_cache_dir=os.environ["TEMP"] + r"\flcache"))
m = FoundryLocalManager.instance
m.download_and_register_eps(["OpenVINOExecutionProvider"])
m.get_catalog().get_model_variant("Phi-3.5-mini-instruct-openvino-gpu:2").download()   # ≈ 2 GB
'@ | & $env:TEMP\flvenv\Scripts\python -
# Move ...\flcache\Microsoft\Phi-3.5-mini-instruct-openvino-gpu-2\v2 to
#  %USERPROFILE%\ONNX\Models\phi-3.5-mini-instruct-openvino-gpu

# OpenVINO integration tests use ONNX_GENAI_OV_MODEL_PATH, else the latest OpenVINO phi-<version> folder there
dotnet test AiNET.Tests --filter FullyQualifiedName~OnnxGenAiOpenVino
```

The `-openvino-npu` variants target the NPU the same way; NVIDIA users pick CUDA-built models (e.g. the `cuda` folders of `microsoft/Phi-3.5-mini-instruct-onnx`) and build with `-p:OnnxRuntimeFlavor=Cuda`.

## 5. Provider registry

`AiProviderEntry` is the persisted row: `Kind`, `Endpoint?` (null → descriptor default), `DisplayName?`, `IsBuiltIn`, `IsEnabled`, `SortOrder`, `PinnedChatModelId?`. `Identity` compares kind and endpoint via `AiProviderEntry.EndpointIdentity`. Network endpoints compare on origin (scheme/host/port), which avoids duplicates when a probe returns a versioned endpoint such as `…/v3`. `file://` endpoints compare on the full local path, so several local model folders can coexist.

`AiProviderRegistry` (implements `IAiProviderRegistry`):

- Persists to `%LocalAppData%\AiNET\providers.json` and writes through under a lock on every mutation.
- Seeds built-in entries from the catalog. Built-in entries can be disabled and have their endpoint edited or reset, but they cannot be removed.
- Migrates the legacy `lan-hosts.json` once; a persisted `Migrated` flag records this.
- Operations: `Add`, `Remove` (bulk), `SetEnabled`, `SetEndpoint`, `ResetEndpoint`, `SetPinnedChatModel`, `Reorder`, `ProbeAsync`, `HasCredential`, `ClearCredential`, `ResetToDefaults`; lookups `DescriptorFor(entry)` and `DescriptorFor(kind)` (the latter lets a host tailor the endpoint editor before an entry exists).

Hosts honor `AiProviderDescriptor.EndpointKind` when editing endpoints: TapeWinNET's `EndpointEditor` shows a one-line address box for `Url` (http/https only), a file picker for `File` and a folder picker for `Folder`, in both the Add and Edit flows of `ProviderManagerWindow`. Prompts show the descriptor's `EndpointHint`, file pickers use its `EndpointFilter`, and pickers open at the current endpoint. The pure conversion `EndpointEditor.TryBuildEndpoint` is unit-tested:

- `Url` input must be an absolute `http(s)://` address with a host. This rejects e.g. `localhost:11434`, which `Uri` would parse with the scheme "localhost".
- `File`/`Folder` input accepts a fully qualified local or UNC path (quotes stripped) or a `file://` URI. Whether it exists is left to `ProbeAsync`.

**Add...** offers the LAN server kinds and ONNX GenAI model folders. The manager hides built-in entries whose kind is not in the host's catalog, because they could be neither used nor removed.

## 6. Discovery

`AiProviderDiscovery.DiscoverAsync(options)` probes in parallel and reports per-provider progress through `IAiInteraction.ShowProviderDiscoveryAsync`. When `AiProviderDiscoveryOptions.Registry` is supplied, it is authoritative:

- disabled entries are skipped (no network cost);
- user entries are probed instead of the legacy `LanEndpoints` list (that list remains as a fallback for headless callers);
- results are ordered by registry `SortOrder`.

Environment variables (`OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, `ANTHROPIC_API_KEY`) and stored credentials feed the cloud probes.

## 7. Credentials — `IAiSecretStore`

| Type | Role |
|---|---|
| `IAiSecretStore` | `Load` / `Save` / `Delete` / `Clear`. |
| `AiSecretKey.For(kind, endpoint)` | Stable non-secret key, e.g. `AiNET:AzureOpenAi@https://contoso.openai.azure.com/`. |
| `CredentialManagerSecretStore` | Windows Credential Manager via CsWin32 (`CredReadW`/`CredWriteW`/`CredDeleteW`/`CredEnumerateW`/`CredFree`). `[SupportedOSPlatform("windows5.1.2600")]`. `Clear()` affects only `AiNET:*` entries. |
| `InMemorySecretStore` | Process-lifetime fallback (non-Windows, tests). |
| `AiSecretStore.CreateDefault()` | Uses Credential Manager on Windows and the in-memory store elsewhere. It is guarded by `OperatingSystem.IsWindowsVersionAtLeast`, so callers stay platform-neutral (CA1416-clean). |

Lifecycle: a stored key is **loaded** before probing. It is **saved** only after a probe succeeds; a failed save is logged and does not block. It is **deleted** when the provider rejects it with 401/403 (`IsAuthFailure`), after which the user is prompted again. Network or endpoint failures do not trigger a key prompt.

## 8. Host interaction — `IAiInteraction`

```csharp
public interface IAiInteraction
{
	Task ShowStatusAsync(string message, CancellationToken ct);
	Task ShowProviderDiscoveryAsync(string providerName, CancellationToken ct);   // default no-op
	Task ShowWarningAsync(string message, CancellationToken ct);                   // default no-op
	Task<AiProviderConfig?> ChooseProviderAsync(IReadOnlyList<AiProviderProbeResult> probes, CancellationToken ct);
	Task<string?> PromptApiKeyAsync(AiProviderDescriptor descriptor, CancellationToken ct);
	Task<Uri?> PromptEndpointAsync(AiProviderDescriptor descriptor, Uri? suggested, CancellationToken ct);

	// Rich provider management + selection. null = cancelled; AiProviderConfig.NoAiProvider = "none".
	Task<AiProviderConfig?> ManageProvidersAsync(
		IAiProviderRegistry registry, AiProviderConfig? current, CancellationToken ct);   // default: null
}
```

Implementations: `TapeWinNET.Services.AiInteractionWpf` (dialogs + `ProviderManagerWindow`) and `FclAiNET.Test.ConsoleAiInteraction` (console; inherits the default `ManageProvidersAsync`).

## 9. `AiSessionFactory` — three entry points

| Method | Prompts? | Used by | Behavior |
|---|---|---|---|
| `TryRestoreAsync(catalog, prefs, ct, logger?, secretStore?)` | **never** | TapeWinNET lazy start | Restores `prefs.LastProviderKind/LastEndpoint/LastChatModelId` with the stored key. Returns `null` if any of these hold: nothing is stored, the provider is unknown, a required key is missing, the probe is unhealthy, or the stored chat model is no longer offered (a changed variant of it is accepted, see `AiChatModelId.Match`). |
| `BuildFromConfigAsync(config, catalog, interaction, ct, …)` | key only | provider manager selection | Skips discovery and selection. Runs a credential/verification loop: prompt for the key if needed, probe, retry only on auth failure. Then builds the session. |
| `BuildAsync(autouseLast, catalog, interaction, prefs, ct, …, registry?)` | yes | console host, legacy | Full flow: optionally try the last-used provider, then run discovery. It auto-uses a single healthy provider (`AutoUseIfSingle`); otherwise it calls `ChooseProviderAsync`. Then it calls `BuildFromConfigAsync`. A convenience overload builds the default catalog. |

A `null` result always means "no AI for now". Consumers must handle it: HelpNET falls back to lexical mode and FCL AI is disabled.

## 10. Session lifetime

- One `IAiSession` per process, owned by the host (TapeWinNET: `AppAiSessionHost`, see [Design-TapeWinHelp.md §6](Design-TapeWinHelp.md#6-ai-session-host-and-provider-ux)).
- `ReplaceProviderAsync` swaps the clients in place and raises `ProviderChanged`. `HelpSessionFactory` subscribes and re-selects the assistant mode live.
- Disposing the session disposes its chat and embedding clients.
- TapeWinNET currently disposes and rebuilds the session when the user changes the provider, rather than calling `ReplaceProviderAsync`. Consumers learn about it through `AppAiSessionHost.SessionChanged`. Both paths are supported.

## 11. Preferences (persisted by the host)

`AiProviderPreferences`: `HasBeenAskedOnce`, `AutoUseIfSingle` (default `true`), `LastProviderKind`, `LastEndpoint`, `LastChatModelId`, `LastEmbeddingModelId`, `UserChoseNone`.

`UserChoseNone` distinguishes an explicit "none" chosen by the user from a provider that is simply unset or no longer working. TapeWinNET stores the object in `AppSettings.AIProviderPrefs`. API keys are never part of it.

## 12. FclAiNET on AiNET

- `FclAiProviderFactory` and `IFclAiInteraction` were **removed**. `FclTranslationResult` moved to its own file.
- `FclAiTranslator` still takes a raw `IChatClient`. Hosts pass `session.ChatClient` (TapeWinNET: `FileFilterPane`; console: `FclAiNET.Test/Program.cs` via `AiSessionFactory.BuildAsync`).
- `FclAiSystemPrompt`, `FclAiTools` and the translator's retry loop are unchanged.

## 13. Tests (`AiNET.Tests`)

| Suite | Coverage |
|---|---|
| `DescriptorRoundTripTests` | JSON round-trip of config, descriptor (incl. endpoint hints; legacy JSON without them yields defaults) and preferences. |
| `OllamaProviderTests` / `OllamaIntegrationTests` | Fake-handler probe and client shape; live tests (auto-skip). |
| `OnnxProviderTests` / `OnnxIntegrationTests` | Descriptor (incl. `File` endpoint kind), probe, vocab handling; real model when `ONNX_MODEL_PATH` is set. |
| `OnnxRuntimeCoexistenceTests` | ORT and ORT GenAI native libraries load side by side (pinned ORT version). Must not dispose an `OgaHandle` (it shuts GenAI down process-wide). |
| `OnnxGenAiProviderTests` / `OnnxGenAiPromptFormatterTests` | Descriptor (incl. default models root), catalog registration and the chat-only catalog filter, folder and models-root probe, model selection by `ChatModelId`, option parsing, lazy client; chat templates, token budget, search-option mapping. |
| `OnnxGenAiIntegrationTests` | Real GenAI CPU model from `ONNX_GENAI_MODEL_PATH`, else the latest CPU `phi-<version>` folder under `%USERPROFILE%\ONNX\Models` (lookup covered by `OnnxGenAiModelFixtureTests`): probe of the folder and of its parent as a models root, replies, system prompt, streaming, output limit, cancellation, built-in template, dispose during generation. |
| `AiChatModelIdTests` | Variant id formatting and splitting, stored-id matching (exact, case, renamed description, gone variant, model gone). |
| `OnnxExecutionProvidersTests` | Declared EP parsing, device class filtering (discrete first, composite selections), no device of the declared class, variant listing and selection (fake device resolver), unavailable CUDA EP in probe and client factory, cache-folder option. |
| `OnnxGenAiOpenVinoTests` | Real OpenVINO GenAI model from `ONNX_GENAI_OV_MODEL_PATH`, else the latest OpenVINO `phi-<version>` folder under `%USERPROFILE%\ONNX\Models` (skipped without one or without a device of its class): device variants in the probe, replies and streaming on the preferred device, another device selected by id without cache. |
| `AiProviderEntryIdentityTests` | Entry identity: network endpoints by origin, `file://` endpoints by full path; two model folders can be added to the registry, the same one only once. |
| `OpenAiCompatibleIntegrationTests` | Live LAN server via `remote-test-settings.json` / `AINET_REMOTE_*` (auto-skip). |
| `CloudProviderTests` | Cloud descriptors, catalog registration, key-less auth-failure probes, Anthropic's null embedder. |
| `SecretStoreTests` | Key derivation; in-memory and Credential Manager round-trips (Windows `SkippableFact`s). |
| `LanHostsRegistryTests` | Legacy JSON round-trip. |
| `SessionLifecycleTests` | `ReplaceProviderAsync` swaps clients, raises `ProviderChanged`, dispose semantics. |

## 13a. Outstanding work

| Item | Worth doing? | Plan (high level) |
|---|---|---|
| **Registry tests** (`AiProviderRegistryTests`): seeding, migration, reorder, endpoint reset, identity de-dup | **Yes.** It is persistent user data and has already had ordering bugs. | Use `OverrideStoragePathForTests` with a temp file; cover each mutation plus reload. |
| **Factory flow tests**: `TryRestoreAsync` (healthy, unhealthy, missing key, retired model) and `BuildFromConfigAsync` (auth retry versus network bail-out) | **Yes.** This logic drives startup UX. | Fake `IAiProvider` + fake `IAiInteraction` recording the call order. |
| `OvmsProvider` unit test (`/v3` routing) | Yes (cheap) | Fake handler asserting the request URIs. |
| `LmStudioProvider` tests and removing the stale "stub" comments | Low | Fake handler for `/v1/models`; update the comments. |
| `DiscoveryTests` (mixed fakes, ordering, disabled entries) | Medium | Fake catalog plus an in-memory registry. |
| Use `ReplaceProviderAsync` in TapeWinNET instead of dispose and rebuild | **No** for now. Rebuild plus `SessionChanged` is simpler, and all consumers already handle it. | — |
| `Custom` provider kind | No. It has no use case, so keep it reserved. | — |
