# Prompt audit for release

Model instruction templates belong in the separate `Vault` repository. Ship its changes with the application. Run `./Tools/CheckVaultPrompts.ps1` before release to check the affected required files and reject reintroduced embedded fallback APIs. This is a targeted release check, not a complete semantic detector for arbitrary new instruction strings.

The audit covered application and editor model call sites, prompt assembly, source adapters, recap/report jobs, soccer generation/prewarming, image context and speech request construction. Existing main generation, source-image, pitch/evaluation, actor and soccer prompts already load from vault files. The following embedded instructions were removed:

| Area | Vault location, relative to `Vault` |
| --- | --- |
| Audience reactions and retry | `<show>/Prompts/Live Reactions/*.md`, for all five shows |
| Completed-episode summary, chunk and condensation | `WWW/Prompts/Episode Reports/*.md` |
| Approved source-to-idea guidance | `WWW/Prompts/Source Generation/*.md` |
| Recap batch reduction, final synthesis and report interpretation | `polbots/Prompts/Recap/*.md`; main bulletin prompt remains `polbots/Prompts/Recap.md` |
| Soccer idea seed fallbacks | Removed; existing `polbots/Prompts/Soccer Mode/Idea Seeds/*.md` are now required |
| Soccer prewarmed interrupt seeds | `polbots/Prompts/Soccer Mode/Interrupt Seeds/*.md` |
| Soccer actor affinity descriptions | `polbots/Prompts/Soccer Mode/Affinities/*.md` |
| Soccer roster contract and recurring fixture guidance | `polbots/Prompts/Soccer Mode/Roster Context.md`, `Scheduled Match.md`, and existing dialogue/behavior templates |
| PBNN editor fixture generation | `pbnn/Prompts/Fixtures/*.md` |

YouTube/Discord source records now carry data rather than duplicated trust instructions. Their source-specific pitch/evaluation templates already define how to treat untrusted viewer input. Approved ideas load their generation guidance from the vault.

`VaultPromptTemplate` checks a show-specific file first, then the corresponding `WWW/Prompts` shared file. A blank show override is an error, not a reason to use the shared version. Missing/blank required templates fail without embedded content. `PromptResolver.BasePath` and this loader use the same vault root. Substitution is single-pass: placeholder-looking source text is not reinterpreted. Arguments for new wrappers:

- Episode chunk/condense: `{0}` is the base summary instruction template.
- Recap report context/final synthesis: `{0}` is the main recap instruction template.
- Soccer roster context: `{0}` is the serialized roster's display text.
- Scheduled soccer match: `{0}` home, `{1}` away, `{2}` premise/history.
- Generic interrupt seed: `{0}` event type. Named seeds and affinities have no arguments.
- PBNN studio fixture: `{0}` fixture source, `{1}` studio marker. Media fixture: `{0}` studio fixture prompt, `{1}` media marker.

User-facing acknowledgments, UI/status messages, machine-readable markers, parser output schemas and source-data labels remain code. Actor voice direction remains authored actor configuration; speech clients do not add hidden writing instructions. Explicit soccer `InterruptSeeds` configuration overrides remain supported.

Validation covers Discord/recap/reporting, source conversion, soccer, prompt/context isolation, YouTube and audience reactions, plus Unity runtime and editor compilation. Tests mock model/network calls; they do not publish or generate paid content. Prompt edits are read on the next use and do not require rebuilding.
