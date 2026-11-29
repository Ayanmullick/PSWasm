using PSWasm;
using PSWasm.Language;

internal static class BlockStatementBoundaryVerification
{
    public static async ValueTask VerifyAsync()
    {
        // Native PowerShell 7.6 supplied the expected output records and parse rejections.
        var cases = new (string Name, string Script, string[] Expected)[]
        {
            ("if-followed-by-expression", "if($true){1} 2", ["1", "2"]),
            ("try-finally-followed-by-expression", "try {1} finally {2} 3", ["1", "2", "3"]),
            ("if-adjacent-without-whitespace", "if($true){1}2", ["1", "2"]),
            ("adjacent-if", "if($false){0} if($true){1} 2", ["1", "2"]),
            ("if-newline", "if($true){1}\n2", ["1", "2"]),
            ("if-semicolon", "if($true){1};2", ["1", "2"]),
            ("elseif-else", "if($false){0} elseif($false){1}\nelseif($true){2}\nelse{3} 4", ["2", "4"]),
            ("else-block", "if($false){1}else{2} 3", ["2", "3"]),
            ("if-with-block-comment", "if($true){1}<# gap #>2", ["1", "2"]),
            ("nested-if", "if($true){if($false){0}else{1} 2} 3", ["1", "2", "3"]),
            ("foreach", "foreach($v in 1,2){$v} 3", ["1", "2", "3"]),
            ("for", "for($i=0;$i -lt 2;$i++){$i} 2", ["0", "1", "2"]),
            ("while", "$i=0; while($i -lt 2){$i; $i++} 2", ["0", "1", "2"]),
            ("do-while", "do{1}while($false) 2", ["1", "2"]),
            ("do-until", "do{1}\nuntil\n($true) 2", ["1", "2"]),
            ("nested-do-conditions", "do{1}while(($false)) do{2}until(($true)) 3", ["1", "2", "3"]),
            ("function", "function Get-BoundaryValue {1} Get-BoundaryValue; 2", ["1", "2"]),
            ("function-with-signature", "function Get-BoundaryValue\n($arg = $(if($true){1}))\n{$arg} Get-BoundaryValue", ["1"]),
            ("switch", "switch(1){1{'matched'} default{'other'}} 'after'", ["matched", "after"]),
            ("try-catch", "try{throw 'x'}catch{'caught'} 'after'", ["caught", "after"]),
            ("try-handler-next-if", "try{1}\ncatch{0}\nfinally{2} if($true){3} 4", ["1", "2", "3", "4"]),
            ("if-assignment", "$answer=if($true){1} 2; $answer", ["2", "1"]),
            ("if-assignment-newline", "$v=\nif($false){1}\nelse{2} 3; $v", ["3", "2"]),
            ("while-assignment", "$i=2; $v=while($i -gt 0){$i; $i--} 'after'; $v", ["after", "2", "1"]),
            ("try-assignment", "$v=try{1}finally{2} 3; $v", ["3", "1", "2"]),
            ("hash-value-block", "$h=@{value=if($true){1}; next=2}; $h.value; $h.next", ["1", "2"]),
            ("scriptblock-command-control", "& {1} | Write-Output; 2", ["1", "2"]),
            ("block-inside-condition", "if($(if($true){$true})){1} 2", ["1", "2"]),
        };

        foreach (var (name, script, expected) in cases)
        {
            var result = await new PowerShellWasmRuntime().ExecuteAsync(script);
            var records = expected.Select(static value => new PowerShellWasmOutputRecord("Output", value));
            if (!result.Records.SequenceEqual(records))
                throw new InvalidOperationException($"Block statement boundary '{name}': expected {string.Join(", ", expected)}, got {result.Text}.");
        }

        var invalid = new (string Name, string Script)[]
        {
            ("missing-elseif-body", "if($true){1} elseif ($true) 2"),
            ("missing-while-body", "while($false) 2"),
            ("missing-do-condition", "do{1} 2"),
            ("do-semicolon-before-condition", "do{1};while($false)"),
            ("missing-try-handler", "try{1} 2"),
            ("pipe-after-if", "if($true){1} | Write-Output"),
            ("chain-after-function", "function Get-BoundaryValue {1} && Get-BoundaryValue"),
            ("chain-after-for", "for(;;){break} || Write-Output 2"),
            ("malformed-following-statement", "if($true){1} while($true)"),
        };
        foreach (var (name, script) in invalid)
        {
            var runtime = new PowerShellWasmRuntime();
            await runtime.ExecuteAsync("$guard='unchanged'");
            var guardedScript = "$guard='changed'; " + script;
            var parserRejected = false;
            try { new PowerShellWasmParser().Parse(guardedScript); }
            catch (InvalidOperationException) { parserRejected = true; }
            var runtimeRejected = false;
            try { await runtime.ExecuteAsync(guardedScript); }
            catch (InvalidOperationException) { runtimeRejected = true; }
            var guard = await runtime.ExecuteAsync("$guard");
            if (!parserRejected || !runtimeRejected || guard.Text != "unchanged")
                throw new InvalidOperationException($"Block statement boundary '{name}' must reject before modifying the session.");
        }

        Console.WriteLine($"Block statement boundaries: {cases.Length} output cases and {invalid.Length} rejection guards passed.");
    }
}
