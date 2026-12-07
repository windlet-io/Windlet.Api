// The fixtures run in parallel, each test on a host of its own (WindletServerFactory) over fakes of its own; a test that changes a
// process-wide static says [NonParallelizable] and runs alone (Windlet.Ui#193). Within a fixture the tests run one at a time, sharing its fields.
// The gate scripts ask for one worker a core and at least 8 (scripts/gate.sh, scripts/gate.ps1).
[assembly: Parallelizable(ParallelScope.Fixtures)]
