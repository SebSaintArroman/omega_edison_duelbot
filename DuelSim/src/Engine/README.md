# Native duel engine adapter

The duel host wraps the native duel, decodes messages into prompts, and projects duel state for search. Start at `DuelHost.cs` to trace the prompt loop and at `OcgDuel.cs` for native handle lifetime.
