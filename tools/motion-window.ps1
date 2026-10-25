# A small always-on-top window that redraws a moving box continuously.
# Used to create deterministic "screen content changes" for transport benchmarks
# without touching the user's mouse or keyboard.
# ASCII-only on purpose (Windows PowerShell 5.1 mis-parses UTF-8 without BOM).
param(
    [int]$W = 640,
    [int]$H = 360,
    [int]$X = 40,
    [int]$Y = 40,
    [int]$Fps = 30
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Watching Motion Source'
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point($X, $Y)
$form.Size = New-Object System.Drawing.Size($W, $H)
$form.TopMost = $true
$form.FormBorderStyle = 'FixedToolWindow'
$form.ShowInTaskbar = $false

$script:phase = 0
$script:form = $form
$script:timer = New-Object System.Windows.Forms.Timer
$script:timer.Interval = [Math]::Max(1, [int](1000 / $Fps))
$script:timer.Add_Tick({
    $script:phase = ($script:phase + 1) % 1000
    $script:form.Invalidate()
})
$form.Add_Paint({
    param($s, $e)
    $g = $e.Graphics
    $g.Clear([System.Drawing.Color]::FromArgb(16, 18, 24))
    $p = $script:phase
    $bw = 60; $bh = 60
    $x = 20 + [int](($s.ClientSize.Width - $bw - 40) * ($p / 1000.0))
    $y = 20 + [int](($s.ClientSize.Height - $bh - 60) * ([Math]::Abs(500 - $p) / 500.0))
    $g.FillRectangle([System.Drawing.Brushes]::OrangeRed, $x, $y, $bw, $bh)
    $g.DrawString(('frame ' + $p), (New-Object System.Drawing.Font('Consolas', 14)), [System.Drawing.Brushes]::White, 10, 10)
    # a band of noise-ish stripes so many tiles change every frame
    for ($i = 0; $i -lt 12; $i++) {
        $yy = 90 + $i * 18
        $x2 = 10 + (($p * (3 + $i)) % [Math]::Max(1, ($s.ClientSize.Width - 40)))
        $g.FillRectangle([System.Drawing.Brushes]::SteelBlue, $x2, $yy, 40, 10)
    }
})

$form.Add_Shown({ $script:timer.Start() })
$form.Add_FormClosed({ $script:timer.Stop() })
[void]$form.Handle
[System.Windows.Forms.Application]::Run($form)
