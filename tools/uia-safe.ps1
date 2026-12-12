# UIA 安全枚举助手（t106 定案后的统一入口）
#
# 背景（t106 受控实验，2026-12-13）：
#   WinUI 3 的 UIA 自动化提供程序在「代码里构造的 UI」（本项目 100% 是 Reactor 代码构造）
#   被**整树枚举**时空引用：Microsoft.UI.Xaml.Controls.dll+0x9DBD、0xc0000005 读 0x0，
#   WER 会写一条 BiliCopilot.UI.exe.<pid>.dmp，进程通常存活（AV 在 UIA 的跨进程 RPC 里被
#   UIAutomationCore/combase 吃掉，客户端拿到 RPC_E_SERVERFAULT）。
#   同构建同实例的对照：不做 UIA → 0 条 dump；做 FindAll(Descendants, TrueCondition) → 出 dump。
#
# 所以自动化脚本一律走本文件的三个函数，不再自己写整树 FindAll：
#   ① Find-UiaFirst      —— 先用**属性条件**找（FindFirst + AndCondition），不物化整棵树；
#   ② Get-UiaElementsSafe —— 需要遍历时用 TreeWalker **限深**（默认 5 层，够到导航项），
#                            NavigationViewItem 之下不再下钻（页面内容永远不碰）；
#   ③ 所有 UIA 调用都包 try/catch，吞掉 RPC_E_SERVERFAULT / InvalidOperationException。
#
# 用法：脚本里 Add-Type 之后 dot-source 本文件：
#   . (Join-Path $PSScriptRoot 'uia-safe.ps1')

Add-Type -AssemblyName UIAutomationClient -ErrorAction SilentlyContinue
Add-Type -AssemblyName UIAutomationTypes -ErrorAction SilentlyContinue

$script:UiaAE = [System.Windows.Automation.AutomationElement]
$script:UiaTS = [System.Windows.Automation.TreeScope]
$script:UiaCond = [System.Windows.Automation.Condition]

# 这些类名的子树不再下钻：导航项、以及虚拟化/回收列表（页内容）
$script:UiaStopClasses = @(
    'Microsoft.UI.Xaml.Controls.NavigationViewItem',
    'Microsoft.UI.Xaml.Controls.ItemsRepeater',
    'Microsoft.UI.Xaml.Controls.ListViewItem'
)

function New-UiaCondition {
    param(
        [string]$AutomationId,
        [string]$Name,
        [string]$ControlTypeName
    )
    $conds = New-Object System.Collections.Generic.List[object]
    if ($AutomationId) {
        $conds.Add((New-Object System.Windows.Automation.PropertyCondition($script:UiaAE::AutomationIdProperty, $AutomationId)))
    }
    if ($Name) {
        $conds.Add((New-Object System.Windows.Automation.PropertyCondition($script:UiaAE::NameProperty, $Name)))
    }
    if ($ControlTypeName) {
        $ct = [System.Windows.Automation.ControlType]::$ControlTypeName
        $conds.Add((New-Object System.Windows.Automation.PropertyCondition($script:UiaAE::ControlTypeProperty, $ct)))
    }
    if ($conds.Count -eq 0) { return $script:UiaCond::TrueCondition }
    if ($conds.Count -eq 1) { return $conds[0] }
    return (New-Object System.Windows.Automation.AndCondition(($conds.ToArray())))
}

# 限深遍历：返回元素数组（默认 5 层；遇到 UiaStopClasses 里的类不再下钻）。
# 每个元素/每次 walker 调用都单独 try/catch —— UIA 的失败是按元素抛的。
function Get-UiaElementsSafe {
    param(
        [Parameter(Mandatory)]$Root,
        [int]$MaxDepth = 5,
        [string[]]$ControlTypeNames = @(),
        [string[]]$StopClasses = $script:UiaStopClasses
    )
    $out = New-Object System.Collections.Generic.List[object]
    $wanted = @()
    foreach ($t in $ControlTypeNames) { if ($t) { $wanted += "ControlType.$t" } }

    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $stack = New-Object System.Collections.Stack
    $stack.Push(@($Root, 0))
    $guard = 0
    while ($stack.Count -gt 0) {
        $guard++
        if ($guard -gt 5000) { break }   # 硬上限：撞上病态树也不至于把脚本拖死
        $item = $stack.Pop()
        $el = $item[0]
        $depth = [int]$item[1]

        $cls = ''
        $ct = ''
        try {
            $cur = $el.Current
            $cls = [string]$cur.ClassName
            $ct = [string]$cur.ControlType.ProgrammaticName
        }
        catch { continue }
        if ($wanted.Count -eq 0 -or $wanted -contains $ct) { $out.Add($el) }
        if ($depth -ge $MaxDepth) { continue }
        if ($StopClasses -contains $cls) { continue }

        $child = $null
        try { $child = $walker.GetFirstChild($el) } catch { continue }
        while ($child -ne $null) {
            $stack.Push(@($child, $depth + 1))
            try { $child = $walker.GetNextSibling($child) } catch { $child = $null }
        }
    }
    return $out.ToArray()
}

# 找第一个匹配元素：先用属性条件（不物化整棵树），命中不到再退回限深遍历。
function Find-UiaFirst {
    param(
        [Parameter(Mandatory)]$Root,
        [string]$AutomationId,
        [string]$Name,
        [string]$ControlTypeName,
        [int]$MaxDepth = 5
    )
    if ($AutomationId -or $Name -or $ControlTypeName) {
        try {
            $cond = New-UiaCondition -AutomationId $AutomationId -Name $Name -ControlTypeName $ControlTypeName
            $hit = $Root.FindFirst($script:UiaTS::Descendants, $cond)
            if ($hit) { return $hit }
        }
        catch { }
    }
    $types = @()
    if ($ControlTypeName) { $types = @($ControlTypeName) }
    foreach ($el in (Get-UiaElementsSafe -Root $Root -MaxDepth $MaxDepth -ControlTypeNames $types)) {
        try {
            $cur = $el.Current
            if ($AutomationId -and $cur.AutomationId -ne $AutomationId) { continue }
            if ($Name -and $cur.Name -ne $Name) { continue }
            return $el
        }
        catch { }
    }
    return $null
}
