# AGENTS.md — smart-relay

## Working rules

- Work in prepare-only mode. Read and edit repository files and perform static checks. The owner runs builds, tests, and live verification. Give the owner the exact commands, prerequisites, and expected results when execution is needed.
- Get explicit authorization before downloading dependencies, installing tools, restoring or building the app, building firmware, or starting services. Live verification includes connecting to brokers or devices, running the app against them, flashing or updating firmware, and sending commands that can change device or relay state.
- Keep changes inside this repository and within the task. Preserve existing local edits. Record problems outside the current task as drafts in `local/issues/`. Follow the [draft format](docs/issues.md#3-draft-format). The owner reviews and publishes the drafts.
- Keep credentials and device-specific values private. Skip files that appear to contain secrets, including `.env` files, keys, certificates, and local configurations containing Wi-Fi or MQTT credentials. Derive configuration shapes from code and declared options. Use placeholders in examples.
- At the end of each task, report the files changed, checks performed, and any verification still needed.
- Write every project document in English, including local plans, issue drafts, and verification notes. Use the owner's language in conversation.

### Git workflow

- `main` is the current default branch. For work that needs commits, use a task branch based on `main` and target `main` in the pull request. Protect other shared branches in the same way if they are introduced.
- Name agent-owned branches `agent/<short-task-name>` or `agent/<issue-number>-<short-task-name>`. Ask before committing to a branch owned by a person. Keep changes in the working tree when the task only calls for file edits.
- Write commit messages in English. Get the owner's authorization before pushing or opening a pull request. Use a draft pull request that describes the changes, any issue addressed, and how to verify the result. The owner merges it.
- When the owner asks for a PR and any required verification is outstanding, apply `pending-verification` and list the remaining checks in a top-level PR conversation comment. Treat those checks as deferred to sprint end unless the owner gives different instructions. Follow the [sprint verification workflow](docs/issues.md#5-sprint-verification).
- Avoid destructive Git operations, including hard resets, history rewrites, and force pushes. When assigned a tracked issue, read its acceptance criteria and dependencies before making changes.

## Project layout

| Path | Role |
| --- | --- |
| [`smart-relay-app/`](smart-relay-app/) | .NET MAUI device management app. Open `Clab.Smart.Relay.sln`. The `Clab.Smart.Relay.App` project contains XAML in `Pages/` and `Components/`, and device models and communication code in `Library/`. |
| [`smart-relay-esp32/`](smart-relay-esp32/) | ESP-IDF firmware. `main/` contains the application entry point and plugins. `components/iot_services/` contains board support, I/O, storage, and shared device data formats. `test/` is the ESP-IDF test project, with component tests in `components/iot_services/test/`. |

- For a change to MQTT topics, device tags, commands, or payloads, check both the app and firmware. Review existing device compatibility, including layouts, units, byte order, and command acknowledgments where applicable.
- Keep generated ESP-IDF files and downloaded components out of changes. Board options are declared in `Kconfig` and pinout headers.
- Keep detailed project documentation in `docs/`, with shared topics at its root and per-project details under `docs/projects/`. Keep these agent instructions focused on operating rules and conventions.
- State project rules in this repository. Use Smart Relay paths and code examples when describing its conventions.

## C# conventions

Apply these rules to new and substantively modified C# code. Keep formatting changes local to the task.

### Naming

- Use descriptive names and avoid abbreviations outside established domain terms. Keep established acronyms uppercase (`API`, `DB`, `UID`, `CRUDA`, `IO`, `MQTT`).
- Use PascalCase for types, methods, and properties, and prefix interfaces with `I`. Use `_camelCase` for private fields and `readonly` when a field is assigned only in the constructor or initializer. Use camelCase for locals and parameters, `T` or `T` followed by a descriptive name for generic type parameters, and UPPER_SNAKE_CASE for enum members.
- Use `Async` for asynchronous methods and place corresponding synchronous and asynchronous versions next to each other. Use `<Name>Settings` and `I<Name>Settings` when introducing a settings class and its interface.
- Reserve single-letter names for lambda parameters and loop counters. Start `for` loop counters with `k`, then use `j` for a nested loop. Use `toRet` for a local that holds the method's return value.

### Layout

- Use four spaces for indentation and block-scoped namespaces. Put opening braces on their own line for namespaces, types, methods, and control blocks. A lambda body may open on the same line as `=>`.
- A single-statement `if`, `else`, or `foreach` can omit braces when its body is on the next line.
- Align declaration columns within a related group using spaces. Align types, names, accessors, and initializers where applicable. Apply the same convention to private fields, abstract and interface members, explicit enum values, and object initializers where alignment improves readability. Write accessors as `{ get; set; }` or `{ get; init; }`.
- Put each attribute on its own line above the member. Leave a blank line between attributed members.
- Wrap long calls and fluent chains with continuation lines indented one level further or aligned on the `.` for member chains.

```csharp
namespace Clab.Smart.Relay.App
{
    internal sealed class DeviceSummary
    {
        public string       DeviceUID    { get; init; }

        public Version      SoftwareRev  { get; init; }

        public DateTime?    LastSeen     { get; init; }
    }
}
```

### Types and comments

- Use `var` when the type is evident from the right-hand side. The app has nullable reference types disabled. Use nullable value types such as `int?` and `DateTime?` for optional value types.
- Use interpolation and `nameof(...)` for strings that identify a symbol. Use `string.Format` with arguments on separate lines when an interpolated string would be too long. For structured logs, use message templates with named PascalCase placeholders and pass values as arguments.
- Use `/// <summary>` on public members whose limits, side effects, or protocol behavior need explanation. Use inline comments to explain reasons and remove commented-out code from new changes.

## Firmware C and C++ conventions

- Use `lower_snake_case` for functions, local names, parameters, and project types. Follow the existing `_t` suffix for types such as `port_conf_t`, and use UPPER_SNAKE_CASE for macros and enum values. Use the existing service prefix for related functions, such as `ctrl_`, `io_`, and `comm_`.
- Use four spaces per indentation level, including inside the C++ namespaces `clab::iot_services` and `clab::plugins`. Match brace placement in the surrounding code. Most C++ functions and control blocks open on the same line, while some headers put namespace braces on the next line.
- Write pointer and reference declarators as `uint8_t *buffer` and `port_conf_t &port_conf`. Use spaces for alignment where adjacent declarations are already arranged in columns.
- Use `#pragma once` for new C++ headers in the project. Preserve the existing C linkage and include guards in C-facing headers and entry points.
- Follow the ESP-IDF conventions already used by the component. Use `esp_err_t` for fallible operations that report ESP-IDF errors, and the module's `ESP_LOG*` tag for diagnostics. Reuse fixed-width integer types in binary payloads and on-device formats.
- Use Doxygen comments (`/// @brief`, `@param`, `@return`, and `@note` as needed) for public firmware interfaces. Call out buffer sizes, units, and thread-safety requirements when they are part of the call contract.
