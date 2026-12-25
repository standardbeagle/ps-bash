/* Signal number, and name, pid, parent and process group of who sends it and who gets it. No arguments, no environment.
   The first probe does not see SIGSTOP (17), so the second one records every kill() of a stop or continue, and of a group.
   A SIGHUP whose sender has just exited comes from the kernel: a group with a stopped member lost its last outside parent. */
#pragma D option quiet
#pragma D option switchrate=4hz
dtrace:::BEGIN { printf("recording\n"); }
proc:::signal-send /args[2] != 0 && args[2] != 20 && execname != "mds"/
{ printf("sig %d from %s %d<%d to %s %d group %d\n", args[2], execname, pid, ppid, args[1]->pr_fname, args[1]->pr_pid, args[1]->pr_pgid); }
syscall::kill:entry /arg1 != 0 && pid != 1 && ((int)arg0 <= 0 || arg1 == 17 || arg1 == 19)/
{ printf("kill(%d,%d) by %s %d<%d group %d\n", (int)arg0, (int)arg1, execname, pid, ppid, curpsinfo->pr_pgid); }
proc:::exit /execname != "ps" && execname != "mdworker_shared"/ /* the machine's own, several a second */
{ printf("exit %s %d<%d group %d\n", execname, pid, ppid, curpsinfo->pr_pgid); }
