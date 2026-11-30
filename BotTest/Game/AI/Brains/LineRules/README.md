# Turn-sequence scoring

`LineTally.cs` records moves during a simulated line. The other files score patterns that depend on the sequence, such as using an effect too late or spending a summon without payoff. Check existing holds when adding a line penalty to avoid charging the same cost twice.
