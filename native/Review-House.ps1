# Optional sample viewer. A positive response only requests the real review in Revit.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Folder,
    [Parameter(Mandatory)][string] $Project,
    [Parameter(Mandatory)][string] $Example
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[Windows.Forms.Application]::EnableVisualStyles()
$form = [Windows.Forms.Form]::new()
$form.Text = "RevitMCP   |   $Example   |   $Project"
$form.StartPosition = 'CenterScreen'
$form.Font = [Drawing.Font]::new('Segoe UI', 10)
$form.AutoScaleMode = 'Font'
$form.BackColor = [Drawing.SystemColors]::Window
$screen = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$form.ClientSize = [Drawing.Size]::new([Math]::Min(1024, $screen.Width - 48), [Math]::Min(820, $screen.Height - 96))
$form.MinimumSize = [Drawing.Size]::new(590,430)
$form.Padding = [Windows.Forms.Padding]::new(16)
$tabs = [Windows.Forms.TabControl]::new()
$tabs.Dock = 'Fill'
$form.Controls.Add($tabs)
$pictures = @()
try {
    $views = @(@('Floor plan','active'),@('Cutaway','cutaway'),@('Exterior','3d'))
    if ($Example -eq 'Juniper') {
        $views = @(@('Ground','plan_1'),@('Upper','plan_2'),@('Ground cut','cutaway_1'),@('Upper cut','cutaway_2'),@('Exterior','3d'))
    }
    foreach ($view in $views) {
        $page = [Windows.Forms.TabPage]::new($view[0])
        $picture = [Windows.Forms.PictureBox]::new()
        $picture.Dock = 'Fill'
        $picture.SizeMode = 'Zoom'
        $picture.BackColor = [Drawing.Color]::FromArgb(34,41,50)
        $picture.Image = [Drawing.Image]::FromFile((Join-Path $Folder ($view[1]+'.png')))
        $pictures += $picture
        $page.Controls.Add($picture)
        $tabs.TabPages.Add($page)
    }
    $caption = [Windows.Forms.Label]::new()
    $caption.Dock = 'Top'
    $caption.Height = 50
    $caption.Text = "Revit rolled back this preview. $Project is unchanged." + [Environment]::NewLine +
        'To keep the house, request a review and click Build house in Revit within two minutes.'
    $form.Controls.Add($caption)
    $actions = [Windows.Forms.FlowLayoutPanel]::new()
    $actions.Dock = 'Bottom'
    $actions.Height = 54
    $actions.Padding = [Windows.Forms.Padding]::new(0,10,0,0)
    $actions.FlowDirection = 'RightToLeft'
    $form.Controls.Add($actions)
    $ask = [Windows.Forms.Button]::new()
    $ask.Text = 'Request build in Revit'
    $ask.Size = [Drawing.Size]::new(202,34)
    $ask.DialogResult = 'OK'
    $actions.Controls.Add($ask)
    $close = [Windows.Forms.Button]::new()
    $close.Text = 'Close preview'
    $close.Size = [Drawing.Size]::new(150,34)
    $close.DialogResult = 'Cancel'
    $actions.Controls.Add($close)
    $form.CancelButton = $close
    $form.AcceptButton = $close
    return ($form.ShowDialog() -eq [Windows.Forms.DialogResult]::OK)
} finally {
    foreach ($p in $pictures) { $p.Image.Dispose() }
    $form.Dispose()
}
