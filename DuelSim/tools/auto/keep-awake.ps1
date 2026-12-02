# Keeps the PC from sleeping while autoloop.sh runs: ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED, refreshed
# every 30 s. The display flag is needed: on Modern Standby PCs the system-required flag alone doesn't stop the idle
# screen-off from dropping into standby (2026-12-01: 16:23-16:46 asleep mid-recheck). Closing the lid still sleeps.
# Exits on its own once the process with Windows id -ParentPid (the loop's bash) is gone.
param([int]$ParentPid = 0)
$s = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);' -Name P -Namespace W -PassThru
while ($true) {
  if ($ParentPid -and -not (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue)) { break }
  [void]$s::SetThreadExecutionState([uint32]2147483651)
  Start-Sleep 30
}
