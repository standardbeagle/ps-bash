## What a nested `bash -c` takes from its caller and its own options. Hand-written for ps-bash; answers recorded from bash 5.2.
## Every case only prints: a pattern that is expanded by mistake shows as file names.

#### Noglob_SetAfterExportShellopts_ReachesTheNestedShell
touch a b
export SHELLOPTS
set -f
bash -c 'echo *'
## stdout: *
## status: 0

#### Noglob_SetAfterExportShellopts_InANestedShell_ReachesItsOwnChild
touch a b
bash -c 'export SHELLOPTS; set -f; bash -c "echo *"'
## stdout: *
## status: 0

#### Noglob_TurnedOffAgain_IsOffInTheChild
touch a b
bash -c 'set -f; export SHELLOPTS; set +f; bash -c "echo *"'
## stdout: a b
## status: 0

#### Shellopts_NotExported_DoesNotReachTheChild
touch a b
bash -c 'set -f; bash -c "echo *"'
## stdout: a b
## status: 0

#### Nounset_InANestedShell_ReachesItsOwnChild
bash -c 'export SHELLOPTS; set -u; bash -c "echo \$nosuch; echo after"; echo status=$?'
## stdout: status=127
## status: 0

#### DashC_LoneDash_EndsTheOptions
bash -c - 'echo one "$0" $1' name x
bash -c -- 'echo two'
bash -e -c - 'false; echo not printed'
echo status=$?
## STDOUT:
one name x
two
status=1
## END
## status: 0
