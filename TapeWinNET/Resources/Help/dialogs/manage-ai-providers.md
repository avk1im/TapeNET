---
id: dialog.manage-ai-providers
title: Manage AI Providers
kind: dialog
host: ProviderManagerWindow
keywords: [AI, provider, LLM, Ollama, LM Studio, OpenAI, Azure, Anthropic, API key, chat model, endpoint, disable AI, ONNX, local model, offline]
intents:
  - "how do I set up AI help"
  - "choose an AI provider"
  - "disable AI assistance"
  - "change the chat model"
  - "remove a stored API key"
  - "use AI help offline"
related:
  - home
ai_excerpt: true
---

# Manage AI Providers

Choose the AI provider and chat model used by Help and the filter assistant, or choose
**none** to turn AI assistance off. Help keeps working without AI, using keyword search.

<!-- TODO: full content. -->

## Provider list

Providers are tried in the order listed. Clear a provider's check box to skip it during discovery.
The status column shows whether the provider responded. The current provider is shown in bold.

## Editing the list

Use **Add...**, **Edit...**, **Reset**, **Remove**, **Move Up** and **Move Down**. Built-in providers can
be edited and disabled, but not removed. Edits to the list are saved immediately, even if you then click **Cancel**.

**Add...** and **Edit...** ask for the address of server-based providers (for example `http://192.168.1.50:11434`).
For the local ONNX GenAI provider, they open a folder picker instead.

## Local AI model (offline)

**ONNX GenAI (in-process)** runs a downloaded chat model inside TapeWin, with no server and no
internet connection. Download an ONNX Runtime GenAI model for the CPU, for example the
`cpu-int4` variant of *Phi-3.5-mini-instruct-onnx*, into its own folder under
`%USERPROFILE%\ONNX\Models`. The provider looks there by default and lists every model folder it
finds (a folder containing `genai_config.json`) in **Chat model**. To use another location, select
the provider, click **Edit...**, and pick either a single model folder or a folder of model folders.
To keep several locations, add one more ONNX GenAI provider per location with **Add...**.
The model loads when you ask your first question, which may take a few seconds and several GB of memory.
Answers are slower than with a server on a GPU, but nothing leaves your computer.

If your TapeWin build includes OpenVINO support, models built for OpenVINO (for example
*Phi-3.5-mini-instruct-openvino-gpu*) run on an Intel GPU or NPU, several times faster. Such a model
appears in **Chat model** once per device, for example
`phi-3.5-mini-instruct-openvino-gpu [GPU.1: Intel(R) Arc(TM) Pro B60 Graphics (dGPU)]`, with the
discrete GPU first; pick the entry to choose the device. Its first load on a device takes longer;
later loads use a cache.

Help's semantic search uses its own built-in embedding model, which needs no setup here.
The log pane reports once whether it loaded.

## Test and API keys

**Test** probes the selected provider. **Clear Key** deletes the stored API key from the Windows Credential Manager.

## Chat model

Pick the chat model to use with the selected provider. The list is enabled when the provider offers
more than one model, e.g. a server with several models or a folder of local ONNX models.

## Selecting

**Select** applies the highlighted provider and model; **Cancel** keeps the current one.
**Reset to Defaults** restores the built-in provider list.

## Controls

**Provider list** — The known AI providers, in discovery order, with enable box, status, endpoint and type.
**Provider commands** — Add, edit, reset, remove, reorder and test providers, or clear a stored API key.
**Chat model** — The chat model used with the selected provider.
**Reset to Defaults** — Restores the built-in provider list and discards custom providers.
