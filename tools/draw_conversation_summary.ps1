Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "output"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outPath = Join-Path $outDir "conversation-summary.png"

$width = 1800
$height = 1100
$bmp = New-Object System.Drawing.Bitmap $width, $height
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

function Brush($hex) {
    return New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($hex))
}

function Pen($hex, $w = 2) {
    return New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml($hex)), $w
}

function Font($size, $style = [System.Drawing.FontStyle]::Regular) {
    return New-Object System.Drawing.Font "Microsoft YaHei UI", $size, $style, [System.Drawing.GraphicsUnit]::Pixel
}

function RoundedRect($x, $y, $w, $h, $r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function FillRound($x, $y, $w, $h, $r, $fillHex, $strokeHex = $null) {
    $path = RoundedRect $x $y $w $h $r
    $g.FillPath((Brush $fillHex), $path)
    if ($strokeHex) {
        $p = New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml($strokeHex)), 2
        $g.DrawPath($p, $path)
        $p.Dispose()
    }
    $path.Dispose()
}

function DrawText($text, $x, $y, $w, $h, $size, $hex, $style = [System.Drawing.FontStyle]::Regular, $align = "Near") {
    $font = Font $size $style
    $brush = Brush $hex
    $format = New-Object System.Drawing.StringFormat
    $format.Alignment = [System.Drawing.StringAlignment]::$align
    $format.LineAlignment = [System.Drawing.StringAlignment]::Near
    $format.Trimming = [System.Drawing.StringTrimming]::EllipsisCharacter
    $rect = New-Object System.Drawing.RectangleF $x, $y, $w, $h
    $g.DrawString($text, $font, $brush, $rect, $format)
    $format.Dispose()
    $brush.Dispose()
    $font.Dispose()
}

function DrawArrow($x1, $y1, $x2, $y2, $hex) {
    $p = New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml($hex)), 5
    $cap = New-Object System.Drawing.Drawing2D.AdjustableArrowCap 7, 7
    $p.CustomEndCap = $cap
    $g.DrawLine($p, $x1, $y1, $x2, $y2)
    $cap.Dispose()
    $p.Dispose()
}

$g.Clear([System.Drawing.ColorTranslator]::FromHtml("#101217"))

$bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush `
    (New-Object System.Drawing.Rectangle 0, 0, $width, $height), `
    ([System.Drawing.ColorTranslator]::FromHtml("#12151d")), `
    ([System.Drawing.ColorTranslator]::FromHtml("#1f2430")), `
    35
$g.FillRectangle($bgBrush, 0, 0, $width, $height)
$bgBrush.Dispose()

DrawText "PocketAgents 对话路线图" 80 56 1100 70 46 "#f7f9ff" ([System.Drawing.FontStyle]::Bold)
DrawText "Telegram 控制 Codex 桌面端：从想法、架构、GUI、IPC，到进展同步和问题修复" 82 122 1300 44 24 "#aeb8c7"

FillRound 80 210 610 770 28 "#171b24" "#2b3344"
DrawText "核心架构" 116 244 300 45 30 "#f7f9ff" ([System.Drawing.FontStyle]::Bold)

$nodes = @(
    @{x=145;y=335;t="Telegram 客户端";s="手机发消息、文件、按钮审批";c="#2aa8ff"},
    @{x=145;y=505;t="PocketAgents Bot";s="轮询、权限、状态、文件转发";c="#22c55e"},
    @{x=145;y=675;t="Codex IPC / Adapter";s="项目发现、线程绑定、turn 转发";c="#a78bfa"},
    @{x=145;y=845;t="Codex 桌面线程";s="实际思考、编辑、生成结果";c="#f59e0b"}
)

foreach ($n in $nodes) {
    FillRound $n.x $n.y 470 98 20 "#222838" "#39445c"
    FillRound ($n.x + 24) ($n.y + 28) 42 42 21 $n.c
    DrawText $n.t ($n.x + 86) ($n.y + 21) 330 32 25 "#ffffff" ([System.Drawing.FontStyle]::Bold)
    DrawText $n.s ($n.x + 86) ($n.y + 56) 340 26 18 "#b9c2d1"
}

DrawArrow 380 435 380 500 "#61708a"
DrawArrow 380 605 380 670 "#61708a"
DrawArrow 380 775 380 840 "#61708a"

FillRound 735 210 985 770 28 "#151923" "#2b3344"
DrawText "我们逐步打磨出的能力" 775 244 560 45 30 "#f7f9ff" ([System.Drawing.FontStyle]::Bold)

$cards = @(
    @{x=775;y=320;t="1. 项目与对话切换";s="/projects 从文字编号进化为项目按钮，再到对话按钮；当前目标是让绑定状态真正可靠。";c="#60a5fa"},
    @{x=1230;y=320;t="2. 文件与图片收发";s="Telegram 上传保存到 .pocketagents-inbox；Codex 生成图片、PPT、代码片段时按需发回。";c="#34d399"},
    @{x=775;y=470;t="3. 实时进展同步";s="子任务进展一条条同步，最终总结后折叠；处理卡顿、重复、过早隐藏等边界情况。";c="#f472b6"},
    @{x=1230;y=470;t="4. 审批联动";s="命令审批与文件改动审批尝试通过 IPC 转发；若桌面端不广播，就需要诊断或替代方案。";c="#fbbf24"},
    @{x=775;y=620;t="5. cc-switch 切换";s="/cc 显示配置按钮，切换后重启 cc-switch 与 Codex，让代理配置真正生效。";c="#a78bfa"},
    @{x=1230;y=620;t="6. Windows 图形界面";s="WinForms 窗口化应用、托盘图标、主题按钮、运行状态、代理与 Bot Token 设置。";c="#fb7185"},
    @{x=775;y=770;t="7. 稳定性修复";s="修复 usage limited 误回旧总结、幽灵 typing、队列卡死、长任务超时与乱码提示。";c="#22d3ee"},
    @{x=1230;y=770;t="8. 当前待收口";s="projects 按钮切换和 chat work 状态机还在最后打磨：让手机端体验像桌面端一样自然。";c="#c4b5fd"}
)

foreach ($c in $cards) {
    FillRound $c.x $c.y 405 118 18 "#202638" "#334059"
    FillRound ($c.x + 18) ($c.y + 20) 10 78 5 $c.c
    DrawText $c.t ($c.x + 44) ($c.y + 18) 330 30 22 "#ffffff" ([System.Drawing.FontStyle]::Bold)
    DrawText $c.s ($c.x + 44) ($c.y + 52) 330 58 17 "#c5cedd"
}

FillRound 80 1010 1640 58 18 "#202638" "#3a465e"
DrawText "一句话总结：我们在把“手机上的 Telegram”变成 Codex 桌面端的远程控制台，一边接 IPC，一边把真实使用中的小坑逐个磨平。" 112 1026 1570 34 22 "#dbe4f0"

$bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()

Write-Output $outPath
