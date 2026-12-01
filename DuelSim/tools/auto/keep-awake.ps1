# Keeps the PC from sleeping while autoloop.sh runs: ES_CONTINUOUS | ES_SYSTEM_REQUIRED, refreshed every minute.
# Exits on its own once the process with Windows id -ParentPid (the loop's bash) is gone.
param([int]$ParentPid = 0)
$s = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);' -Name P -Namespace W -PassThru
while ($true) {
  if ($ParentPid -and -not (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue)) { break }
  [void]$s::SetThreadExecutionState([uint32]2147483649)
  Start-Sleep 30
}
