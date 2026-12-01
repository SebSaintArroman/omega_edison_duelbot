You are a stage of the unattended replay-miss loop (DuelSim/tools/auto/autoloop.sh). Nobody is watching: never ask
questions. The DuelSim build failed. Read the errors in the build output named below (grep " error " | sort -u | head -20),
fix them with the smallest change that keeps the intent of the code (read DuelSim/out/auto/STATE.md for what the last
stage changed), then run `DuelSim/tools/auto/build.sh` until it succeeds. Never run `dotnet build` on BotTest, never
stop processes, never commit. Note the fix in DuelSim/out/auto/STATE.md (one line) and write DuelSim/out/auto/STATUS:
`STATUS: build fixed` or `STATUS: blocked: <why>`.
