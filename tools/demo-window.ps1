# Screenception demo window - placed on the virtual display; only visible through viewer
param(
    [string]$Title = 'VIRTUAL-SCREEN TEST WINDOW'
)

Add-Type -AssemblyName System.Windows.Forms, System.Drawing

$form = New-Object System.Windows.Forms.Form
$form.Text = $Title
$form.BackColor = [System.Drawing.Color]::FromArgb(24, 106, 190)
$form.Width = 860
$form.Height = 480
$form.StartPosition = 'Manual'
$form.Left = 220
$form.Top = 160

$label = New-Object System.Windows.Forms.Label
$label.Text = "THIS WINDOW LIVES ON THE VIRTUAL DISPLAY`r`n`r`nThere is no physical screen here.`r`nYou can only see it through the Screenception viewer."
$label.ForeColor = [System.Drawing.Color]::White
$label.Font = New-Object System.Drawing.Font('Segoe UI', 16)
$label.Dock = 'Fill'
$label.TextAlign = 'MiddleCenter'
$form.Controls.Add($label)

[System.Windows.Forms.Application]::Run($form)
