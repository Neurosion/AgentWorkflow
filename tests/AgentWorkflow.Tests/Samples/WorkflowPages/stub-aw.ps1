# Test double for aw: runs the real CLI, but exits 1 for one verb on one workflow file. Optionally drops a marker file.
# Options -Dll, -FailVerb, -FailFile, -Marker come first; the rest is the aw command line. No param block: aw's own --out would bind as a parameter prefix.
$options = @{}
$i = 0
while ($i -lt $args.Count -and $args[$i] -match '^-(Dll|FailVerb|FailFile|Marker)$') { $options[$Matches[1]] = $args[$i + 1]; $i += 2 }
$rest = @($args | Select-Object -Skip $i)
if ($options.Marker) { Set-Content -Path $options.Marker -Value 'ran' }
if ($options.FailVerb -and $rest[0] -eq $options.FailVerb) {
  $file = $rest[$rest.IndexOf('--file') + 1]
  if ($file -like "*$($options.FailFile)") { [Console]::Error.WriteLine("stub: $($options.FailVerb) refused for $($options.FailFile)"); exit 1 }
}
& dotnet $options.Dll @rest
exit $LASTEXITCODE
