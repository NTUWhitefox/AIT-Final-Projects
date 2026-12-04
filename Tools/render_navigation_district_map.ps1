param(
    [Parameter(Mandatory = $true)][string]$Layout,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$data = Get-Content -LiteralPath $Layout -Raw -Encoding UTF8 | ConvertFrom-Json
$nodes = @{}
foreach ($node in $data.junctions) { $nodes[$node.id] = $node }
$xs = $data.junctions.x | Measure-Object -Minimum -Maximum
$ns = $data.junctions.north | Measure-Object -Minimum -Maximum
$scale = [Math]::Min(990 / ($xs.Maximum - $xs.Minimum), 770 / ($ns.Maximum - $ns.Minimum))

$image = [Drawing.Bitmap]::new(1410, 1010)
$graphics = [Drawing.Graphics]::FromImage($image)
$graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$title = [Drawing.Font]::new('Microsoft JhengHei UI', 31, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$body = [Drawing.Font]::new('Microsoft JhengHei UI', 18, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
$small = [Drawing.Font]::new('Microsoft JhengHei UI', 14, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)

function Color($hex) { [Drawing.ColorTranslator]::FromHtml($hex) }
function Project([double]$x, [double]$north) {
    [Drawing.PointF]::new(58 + ($x - $xs.Minimum) * $scale, 146 + ($ns.Maximum - $north) * $scale)
}
function ProjectWorld($point) { Project ($point.x + 340) ($point.z + 75) }
function Stroke([Drawing.PointF[]]$points, [string]$color, [float]$width) {
    $pen = [Drawing.Pen]::new((Color $color), $width)
    try {
        $pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
        $pen.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
        $graphics.DrawLines($pen, $points)
    } finally { $pen.Dispose() }
}
function Label([string]$value, $font, [float]$x, [float]$y, [string]$hex = '#243642') {
    $brush = [Drawing.SolidBrush]::new((Color $hex))
    try { $graphics.DrawString($value, $font, $brush, $x, $y) }
    finally { $brush.Dispose() }
}
function Disc($point, [float]$r, [string]$hex) {
    $brush = [Drawing.SolidBrush]::new((Color $hex))
    try { $graphics.FillEllipse($brush, ($point.X - $r), ($point.Y - $r), (2 * $r), (2 * $r)) }
    finally { $brush.Dispose() }
}
function Arrow($a, $b, $color = '#185881') {
    $length = [Math]::Sqrt(($b.X - $a.X) * ($b.X - $a.X) + ($b.Y - $a.Y) * ($b.Y - $a.Y))
    if ($length -lt .1) { return }
    $dx = ($b.X - $a.X) / $length
    $dy = ($b.Y - $a.Y) / $length
    $tip = [Drawing.PointF]::new(($a.X + 8 * $dx), ($a.Y + 8 * $dy))
    $left = [Drawing.PointF]::new(($a.X - 5 * $dx - 4 * $dy), ($a.Y - 5 * $dy + 4 * $dx))
    $right = [Drawing.PointF]::new(($a.X - 5 * $dx + 4 * $dy), ($a.Y - 5 * $dy - 4 * $dx))
    $ink = [Drawing.SolidBrush]::new((Color $color))
    try { $graphics.FillPolygon($ink, [Drawing.PointF[]]@($tip, $left, $right)) }
    finally { $ink.Dispose() }
}

try {
    $graphics.Clear((Color '#F4F3ED'))
    Label '不規則街區｜道路與事件位置' $title 52 32
    $managed = @($data.junctions | Where-Object { $_.phaseA.Length -gt 0 }).Count
    $buildingFill = [Drawing.SolidBrush]::new((Color '#D9D2C6'))
    try {
        foreach ($plot in $data.builtPlots) {
            $outline = [Drawing.PointF[]]@($plot.boundary | ForEach-Object { ProjectWorld $_ })
            $graphics.FillPolygon($buildingFill, $outline)
        }
    } finally { $buildingFill.Dispose() }
    $cornerFill = [Drawing.SolidBrush]::new((Color '#668D81'))
    try {
        foreach ($plot in $data.fittedCorners) {
            $outline = [Drawing.PointF[]]@($plot.boundary | ForEach-Object { ProjectWorld $_ })
            $graphics.FillPolygon($cornerFill, $outline)
        }
    } finally { $cornerFill.Dispose() }
    foreach ($space in $data.openSpaces) {
        $top = Project ($space.x - $space.width / 2) ($space.north + $space.depth / 2)
        $label = switch ($space.id) { 'park' { '公園' } 'school-yard' { '校地' } 'market-plaza' { '市集空地' } }
        $fill = [Drawing.SolidBrush]::new((Color '#D5DFCE'))
        try { $graphics.FillRectangle($fill, $top.X, $top.Y, [float]($space.width * $scale), [float]($space.depth * $scale)) }
        finally { $fill.Dispose() }
        Label $label $small ($top.X + 3) ($top.Y + 3) '#456347'
    }

    foreach ($passage in $data.rearPassages) {
        Stroke @((Project $passage.start.x $passage.start.north), (Project $passage.end.x $passage.end.north)) '#887C69' ($passage.width * $scale)
    }
    foreach ($street in $data.streets) {
        $a = $nodes[$street.from]; $b = $nodes[$street.to]
        $roadColor = if (($street.from -eq 'review-west' -and $street.to -eq 'review-east') -or
            ($street.from -eq 'centre-south' -and $street.to -eq 'centre-north') -or
            ($street.from -like 'school-*' -and $street.to -like 'school-side-*') -or
            ($street.from -like 'school-back-*' -and $street.to -like 'school-back-*') -or
            ($street.from -eq 'school-side-south' -and $street.to -eq 'school-back-east') -or
            ($street.from -eq 'west-inlet' -and $street.to -eq 'west-alley-turn') -or
            ($street.from -eq 'west-alley-turn' -and $street.to -eq 'near-inlet') -or
            ($street.from -eq 'near-inlet' -and $street.to -eq 'school-back-west')) { '#B97720' }
        elseif ($street.lanesPerDirection -eq 2) { '#7F939D' }
        elseif ($street.raisedSidewalk) { '#A2ADAC' }
        else { '#BDC6C3' }
        if ($street.curved) {
            $points = for ($i = 0; $i -le 32; $i++) {
                $t = $i / 32; $u = 1 - $t
                Project ($u*$u*$a.x + 2*$u*$t*$street.controlX + $t*$t*$b.x) ($u*$u*$a.north + 2*$u*$t*$street.controlNorth + $t*$t*$b.north)
            }
        } elseif ($street.endWidth -gt 0) {
            for ($i = 0; $i -lt 10; $i++) {
                $t = $i / 10; $next = ($i + 1) / 10
                $p = Project ($a.x + ($b.x - $a.x)*$t) ($a.north + ($b.north - $a.north)*$t)
                $q = Project ($a.x + ($b.x - $a.x)*$next) ($a.north + ($b.north - $a.north)*$next)
                Stroke @($p,$q) $roadColor (($street.width + ($street.endWidth - $street.width)*$t) * $scale)
            }
            continue
        } else {
            $points = @((Project $a.x $a.north), (Project $b.x $b.north))
        }
        Stroke $points $roadColor ($street.width * $scale)
    }

    $routeWorld = $data.routes[0].samples
    $trace = @($routeWorld | ForEach-Object { ProjectWorld $_ })
    Stroke $trace '#F4F3ED' 6.4
    Stroke $trace '#185881' 3.2
    $elapsed = 0; $nextArrow = 62
    for ($i = 1; $i -lt $trace.Count; $i++) {
        $a = $trace[$i - 1]; $b = $trace[$i]
        $length = [Math]::Sqrt(($b.X - $a.X)*($b.X - $a.X) + ($b.Y - $a.Y)*($b.Y - $a.Y))
        while ($length -gt .1 -and ($elapsed + $length) -ge $nextArrow) {
            $t = ($nextArrow - $elapsed) / $length
            Arrow ([Drawing.PointF]::new(($a.X + $t*($b.X-$a.X)), ($a.Y + $t*($b.Y-$a.Y)))) $b
            $nextArrow += 132
        }
        $elapsed += $length
    }
    $kilometres = '{0:F2}' -f ($elapsed / (1000 * $scale))
    Label "$($data.streets.Count) 段道路 · $managed 個號誌路口 · 約 $kilometres km 環線" $body 53 86 '#50616B'
    Disc $trace[0] 8 '#F4F3ED'
    Disc $trace[0] 5.5 '#185881'
    Label '起終點' $small ($trace[0].X - 18) ($trace[0].Y + 14)

    foreach ($node in $data.junctions | Where-Object { $_.phaseA.Length -gt 0 }) {
        $p = Project $node.x $node.north
        $p.X += 8; $p.Y -= 11
        Disc $p 7 '#F4F3ED'
        Disc $p 4.6 '#9D3E47'
    }
    foreach ($site in $data.eventSites) {
        $p = ProjectWorld $site.start
        if ($site.kind -eq 'navigation') {
            $p.Y += 14
            Disc $p 7 '#F4F3ED'
            Disc $p 5 '#137668'
            Label $site.id $small ($p.X - 23) ($p.Y + 8) '#0F5D53'
        } else {
            $color = if ($site.kind -eq 'lane-change') { '#855531' } else { '#765184' }
            $q = ProjectWorld $site.end
            $p.Y += 15; $q.Y += 15
            Stroke @($p,$q) $color 4
            Label $site.id $small (($p.X + $q.X) / 2 - 23) (($p.Y + $q.Y) / 2 + 8) $color
        }
    }

    $pinColor = '#A65833'
    for ($i = 0; $i -lt $data.teleportPoints.Length; $i++) {
        $point = $data.teleportPoints[$i]
        $p = ProjectWorld $point.position
        $angle = $point.yaw * [Math]::PI / 180
        $dx = [Math]::Sin($angle); $dy = -[Math]::Cos($angle)
        Arrow ([Drawing.PointF]::new(($p.X + 15 * $dx), ($p.Y + 15 * $dy))) ([Drawing.PointF]::new(($p.X + 28 * $dx), ($p.Y + 28 * $dy))) $pinColor
        Disc $p 12 $pinColor
        $number = ($i + 1).ToString()
        $numberSize = $graphics.MeasureString($number, $small)
        Label $number $small ($p.X - $numberSize.Width / 2) ($p.Y - 9.3) '#FFFFFF'
    }

    $legendX = 1100; $legendY = 201
    Label '圖例' $body $legendX 158
    foreach ($entry in @(
        @('#7F939D', '四車道幹道', 13), @('#A2ADAC', '聯絡道', 9), @('#BDC6C3', '住宅巷弄', 5),
        @('#B97720', '住宅貫通巷', 5), @('#887C69', '院內步行通道', 3), @('#185881', '主試騎環線', 3),
        @('#9D3E47', '號誌路口', 0), @('#137668', '導航決策點', 0),
        @('#855531', '預留換道路段', 4), @('#765184', '預留障礙路段', 4), @('#D9D2C6', '街廓建物', 9),
        @('#668D81', '新補的轉角端棟', 8)
    )) {
        $p = [Drawing.PointF]::new($legendX + 14, $legendY + 11)
        if ($entry[2] -eq 0) { Disc $p 5 $entry[0] }
        else { Stroke @($p, [Drawing.PointF]::new(($p.X + 23), $p.Y)) $entry[0] $entry[2] }
        Label $entry[1] $body ($legendX + 52) $legendY
        $legendY += 35
    }
    if ($data.teleportPoints.Length -gt 0) {
        Label '傳送編號 · 箭頭為朝向' $body $legendX 657 $pinColor
    }
    Stroke @([Drawing.PointF]::new(1114, 815), [Drawing.PointF]::new((1114 + 100 * $scale), 815)) '#526575' 2
    Label '100 m' $small 1110 826 '#50616B'
    Label '↑ 北' $body 1110 884
    $image.Save($Output, [Drawing.Imaging.ImageFormat]::Png)
} finally {
    $small.Dispose(); $body.Dispose(); $title.Dispose()
    $graphics.Dispose(); $image.Dispose()
}
