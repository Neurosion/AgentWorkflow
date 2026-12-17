# Regenerates samples/agentworkflow.dogfood.workflow.yaml from samples/agentworkflow.workflow.yaml:
# root id prefixes PROJ- -> AGENTWF-US-, PROJ-SPIKE- -> AGENTWF-SPIKE- and PROJ-IMPR- -> AGENTWF-IMPR-, plus a header note.
# DogfoodWorkflowTests pins the copy to this output.
$samples = Join-Path $PSScriptRoot '..\samples'
$source = Join-Path $samples 'agentworkflow.workflow.yaml'
$target = Join-Path $samples 'agentworkflow.dogfood.workflow.yaml'
$note = '# This repo serves this file for its own items (AGENTWF- prefixes); DogfoodWorkflowTests pins it to agentworkflow.workflow.yaml. Regenerate: scripts/new-dogfood-workflow.ps1.'
$text = [IO.File]::ReadAllText($source)
$text = $text.Replace('id-prefix: PROJ-IMPR-,', 'id-prefix: AGENTWF-IMPR-,').Replace('id-prefix: PROJ-SPIKE-,', 'id-prefix: AGENTWF-SPIKE-,').Replace('id-prefix: PROJ-,', 'id-prefix: AGENTWF-US-,')
$result = $note + "`n" + $text
[IO.File]::WriteAllText($target, $result, [Text.UTF8Encoding]::new($false))
