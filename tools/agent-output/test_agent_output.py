"""Run: python3 -m unittest discover -s tools/agent-output"""
import json
import os
import stat
import subprocess
import tempfile
import time
import unittest

HOOK = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'agent-output-hook.py')
PLAIN = [f'line {n} of a long and quite ordinary listing' for n in range(1, 601)]


class HookTest(unittest.TestCase):
    def setUp(self):
        home = tempfile.TemporaryDirectory()
        self.addCleanup(home.cleanup)
        self.home = home.name
        self.store = os.path.join(self.home, '.cache/ps-bash/agent-output')

    def run_hook(self, stdin, **env):
        return subprocess.run([HOOK], input=stdin, capture_output=True, env={'HOME': self.home, **env})

    def result(self, stdout, command='some-command', env=None, **fields):
        """The whole replaced tool result, or None when the hook left it."""
        response = {'stdout': stdout, 'stderr': '', 'interrupted': False, 'isImage': False, **fields}
        event = {'hook_event_name': 'PostToolUse', 'tool_input': {'command': command}, 'tool_response': response}
        run = self.run_hook(json.dumps(event).encode(), **env or {})
        self.assertEqual((run.returncode, run.stderr), (0, b''))
        return json.loads(run.stdout)['hookSpecificOutput']['updatedToolOutput'] if run.stdout else None

    def shown(self, lines, **more):
        return self.result('\n'.join(lines), **more)['stdout'].split('\n')

    def saved(self):
        return sorted(os.path.join(self.store, f) for f in os.listdir(self.store) if f.endswith('.txt'))

    def test_both_ends_on_whole_lines_and_one_mark(self):
        shown = self.shown(PLAIN)
        at = [n for n, line in enumerate(shown) if line.startswith('[agent-output: ')]
        self.assertEqual(len(at), 1)
        head, tail = shown[:at[0]], shown[at[0] + 1:]
        self.assertEqual(head, PLAIN[:len(head)])
        self.assertEqual(tail, PLAIN[-len(tail):])
        self.assertGreater(len(head), len(tail))
        self.assertLess(len('\n'.join(shown)), 12_500)

    def test_the_named_command_shows_exactly_what_is_left_out(self):
        shown = self.shown(PLAIN, env={'XDG_CACHE_HOME': os.path.join(self.home, 'with a space')})
        at = next(n for n, line in enumerate(shown) if line.startswith('[agent-output: '))
        command = shown[at].split('To see them: ')[1].rstrip(']')
        printed = subprocess.run(['bash', '-c', command], capture_output=True, text=True).stdout.splitlines()
        self.assertEqual(shown[:at] + printed + shown[at + 1:], PLAIN)

    def test_errors_and_failed_tests_in_the_middle_stay(self):
        report = ['src/a.cs(3,14): error CS0103: The name x does not exist', 'plain', '--- FAIL: TestSum (0.00s)',
                  '    sum_test.go:12: got 3', '        want 4', 'plain', 'npm WARN deprecated thing', 'plain',
                  'E   assert 1 == 2', 'Expected: 1', 'Actual:   2', 'Received: 9', 'ValueError: bad',
                  '  ✗ adds numbers', 'plain',
                  'Traceback (most recent call last):', '  File "a.py", line 3, in get', '_queue.Empty', 'plain',
                  'CONFLICT (content): Merge conflict in a.cs', 'Killed', 'connect: Connection refused', 'plain',
                  'Process exited with code 137', 'app.User.DoesNotExist: 7', 'jinja2.TemplateNotFound: a']
        shown = self.shown(PLAIN[:300] + report + PLAIN[300:])
        self.assertEqual([line for line in report if line not in shown and line != 'plain'], [])

    def test_a_result_that_is_all_errors_is_left(self):
        self.assertIsNone(self.result('\n'.join(f'error: number {n} is wrong' for n in range(900))))

    def test_short_results_are_left(self):
        self.assertIsNone(self.result('x  \n' * 2_999))
        self.assertIsNone(self.result(''))
        self.assertFalse(os.path.exists(self.store))

    def test_a_result_of_one_huge_line_is_left(self):
        self.assertIsNone(self.result('{"a": 1}, ' * 2_500))
        self.assertIsNone(self.result('\n'.join(PLAIN[:20]) + '\n' + 'x' * 20_000))

    def test_the_saved_file_is_complete_and_private(self):
        text = '\n'.join(PLAIN) + '\ttrailing \r\n  é☃\n\n'
        self.result(text)
        [path] = self.saved()
        with open(path, 'rb') as f:
            self.assertEqual(f.read(), text.encode())
        self.assertEqual(stat.S_IMODE(os.stat(path).st_mode), 0o600)
        self.assertEqual(stat.S_IMODE(os.stat(self.store).st_mode), 0o700)

    def test_reading_the_saved_file_is_not_cut(self):
        self.result('\n'.join(PLAIN))
        self.assertIsNone(self.result('\n'.join(PLAIN), command=f"sed -n '1,600p' {self.saved()[0]}"))

    def test_saved_files_are_removed_by_age(self):
        self.result('\n'.join(PLAIN))
        [old] = self.saved()
        past = time.time() - 4 * 86_400
        os.utime(old, (past, past))
        self.result('\n'.join(PLAIN))
        self.assertIn(old, self.saved(), 'tidied again within ten minutes')
        os.utime(os.path.join(self.store, '.tidied'), (past, past))
        self.result('\n'.join(PLAIN))
        self.assertNotIn(old, self.saved())
        self.assertEqual(len(self.saved()), 2)

    def test_saved_files_are_bounded_in_size_oldest_first(self):
        os.makedirs(self.store)
        for n in range(3):
            path = os.path.join(self.store, f'{n}.txt')
            with open(path, 'wb') as f:
                f.truncate(45_000_000)
            os.utime(path, (time.time() - 100 + n,) * 2)
        self.result('\n'.join(PLAIN))
        names = [os.path.basename(path) for path in self.saved()]
        self.assertEqual(('0.txt' in names, '1.txt' in names, '2.txt' in names, len(names)), (False, True, True, 3))

    def test_a_result_claude_code_already_cut_is_read_from_its_file(self):
        lines = [f'{n} {"x" * 60}' for n in range(3_000)] + ['error: at the very end']
        whole = os.path.join(self.home, 'whole.txt')
        with open(whole, 'w') as f:
            f.write('\n'.join(lines))
        result = self.result('\n'.join(lines)[:30_000], persistedOutputPath=whole, persistedOutputSize=1)
        self.assertNotIn('persistedOutputPath', result)
        self.assertTrue(result['stdout'].endswith('\nerror: at the very end'))
        self.assertIn('30,000 characters at a time', result['stdout'])

    def test_a_result_too_long_with_its_errors_stays_with_claude_code(self):
        whole = os.path.join(self.home, 'whole.txt')
        text = '\n'.join(f'warning: number {n} {"z" * 60}' for n in range(3_000))
        with open(whole, 'w') as f:
            f.write(text)
        self.assertIsNone(self.result(text[:30_000], persistedOutputPath=whole))

    def test_search_results_name_a_path_once_per_file(self):
        hits = [f'src/some/long/folder/Name{n // 50}.cs:{n}:    call({n})  ' for n in range(300)]
        shown = self.shown(hits)
        self.assertIn('same lines in fewer characters', shown[0])
        self.assertEqual(shown[1:4], ['src/some/long/folder/Name0.cs', '0:    call(0)', '1:    call(1)'])
        self.assertEqual(len(shown), 1 + 6 + 300)

    def test_a_shorter_form_without_gaps_says_so(self):
        hits = [f'src/some/folder/Name{n // 50}.cs:{n}: an error {"y" * 60} {n}' for n in range(290)]
        shown = self.shown(hits)
        self.assertIn('same lines in fewer characters', shown[0])
        self.assertEqual(len(shown), 1 + 6 + 290)

    def test_dated_file_names_are_not_search_results(self):
        names = [f'web.2026-01-{n:03}.log' for n in range(900)]
        self.assertLessEqual({line for line in self.shown(names) if not line.startswith('[')}, set(names))

    def test_paths_stay_where_a_group_could_seem_to_go_on(self):
        hits = [f'src/some/long/folder/Name.cs:{n}: call' for n in range(400)]
        self.assertIn(hits[0], self.shown(hits[:1] + ['3:from another tool'] + hits[1:]))

    def test_equal_lines_are_counted(self):
        shown = self.shown(['start'] + ['waiting for the server'] * 900 + ['end'])
        self.assertEqual(shown[1:], ['start', 'waiting for the server', '[the line above 899 more times]', 'end'])

    def test_the_switch(self):
        text = '\n'.join(PLAIN)
        name = 'AGENT_OUTPUT_MAX_CHARS'
        self.assertIsNone(self.result(text, env={name: '0'}))
        self.assertIsNone(self.result(text, command=f'{name}=0 cat big'))
        self.assertIsNone(self.result(text, env={name: '100000'}))
        self.assertIsNotNone(self.result(text, command=f'{name}=5000 cat big', env={name: '0'}))
        self.assertIsNone(self.result(text, command=f'cd x && A=1 {name}=0 cat big'))
        self.assertIsNotNone(self.result(text, command=f'grep -rn "{name}=0" .'))

    def test_other_fields_stay(self):
        result = self.result('\n'.join(PLAIN), stderr='note', gitOperation={'a': 1})
        self.assertEqual((result['stderr'], result['gitOperation'], result['interrupted']), ('note', {'a': 1}, False))

    def test_any_fault_leaves_the_result_and_prints_none_of_it(self):
        event = {'tool_input': {'command': 'x'}, 'tool_response': {'stdout': 'secret\n' * 3_000 + '\n'.join(PLAIN)}}
        good = json.dumps(event).encode()
        blocked = os.path.join(self.home, 'blocked')
        open(blocked, 'w').close()
        for stdin, env in ((b'{', {}), (b'{}', {}), (good, {'XDG_CACHE_HOME': blocked}),
                           (good, {'AGENT_OUTPUT_MAX_CHARS': 'many'})):
            run = self.run_hook(stdin, **env)
            self.assertEqual((run.returncode, run.stdout), (1, b''))
            self.assertIn(b'result left as it was', run.stderr)
            self.assertNotIn(b'secret', run.stderr)


if __name__ == '__main__':
    unittest.main()
