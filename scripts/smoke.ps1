#Requires -Version 7.0
param(
    [string]$Booking = 'http://127.0.0.1:8080',
    [string]$Notifications = 'http://127.0.0.1:8081'
)

$ErrorActionPreference = 'Stop'

function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Wait-Until([scriptblock]$Condition, [string]$Message) {
    $deadline = [datetime]::UtcNow.AddSeconds(60)
    do {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 500
    } while ([datetime]::UtcNow -lt $deadline)
    throw $Message
}

foreach ($baseUrl in @($Booking, $Notifications)) {
    Wait-Until {
        try {
            (Invoke-WebRequest "$baseUrl/health" -TimeoutSec 2).StatusCode -eq 200
        } catch { $false }
    } "API unavailable at $baseUrl"
    $spec = Invoke-RestMethod "$baseUrl/openapi/v1.json"
    Assert-True ($null -ne $spec.paths) "OpenAPI unavailable at $baseUrl"
}

$catalog = Invoke-WebRequest "$Booking/tables"
$tables = @($catalog.Content | ConvertFrom-Json)
Assert-True ($tables.Count -eq 3) 'Expected three seeded tables.'
$cached = Invoke-WebRequest "$Booking/tables"
Assert-True ($cached.Headers['X-Cache'][0] -eq 'HIT') 'Expected Redis cache hit.'
$table = $tables[0]
$start = [datetime]::UtcNow.Date.AddDays(1).AddMinutes((Get-Random -Maximum 1320))
$end = $start.AddHours(1)
$body = @{
    tableId = $table.id
    startsAt = $start.ToString('o')
    endsAt = $end.ToString('o')
    guests = 2
} | ConvertTo-Json
$availability = "$Booking/tables/availability?startsAt=$([uri]::EscapeDataString($start.ToString('o')))&endsAt=$([uri]::EscapeDataString($end.ToString('o')))&guests=2"
function Test-TableAvailable {
    (Invoke-RestMethod $availability).id -contains $table.id
}

$ids = @([guid]::NewGuid(), [guid]::NewGuid(), [guid]::NewGuid())
$client = [System.Net.Http.HttpClient]::new()
try {
    Assert-True (Test-TableAvailable) 'Expected table to be available before booking.'
    $pending = foreach ($id in $ids[0..1]) {
        $content = [System.Net.Http.StringContent]::new($body, [System.Text.Encoding]::UTF8, 'application/json')
        $client.PutAsync("$Booking/reservations/$id", $content)
    }
    $statuses = @($pending | ForEach-Object {
        $response = $_.GetAwaiter().GetResult()
        try { [int]$response.StatusCode } finally { $response.Dispose() }
    })
    Assert-True ($statuses -contains 201 -and $statuses -contains 409) "Expected concurrent requests to return 201 and 409. Received $statuses."
    $winner = $ids[[array]::IndexOf($statuses, 201)]

    $repeated = Invoke-WebRequest "$Booking/reservations/$winner" -Method Put -ContentType application/json -Body $body
    Assert-True ($repeated.StatusCode -eq 200) 'Expected idempotent retry to return 200.'
    $different = $body | ConvertFrom-Json
    $different.guests = 1
    $conflict = Invoke-WebRequest "$Booking/reservations/$winner" -Method Put -ContentType application/json -Body ($different | ConvertTo-Json) -SkipHttpErrorCheck
    Assert-True ($conflict.StatusCode -eq 409) 'Expected conflict when reusing an ID with different data.'
    Assert-True (!(Test-TableAvailable)) 'Booked table must disappear from availability.'
    $stored = Invoke-RestMethod "$Booking/reservations/$winner"
    Assert-True ($stored.id -eq "$winner" -and !$stored.cancelledAt) 'Expected active reservation.'

    $adjacent = $body | ConvertFrom-Json
    $adjacent.startsAt = $end.ToString('o')
    $adjacent.endsAt = $end.AddHours(1).ToString('o')
    $response = Invoke-WebRequest "$Booking/reservations/$($ids[2])" -Method Put -ContentType application/json -Body ($adjacent | ConvertTo-Json)
    Assert-True ($response.StatusCode -eq 201) 'Expected adjacent reservation to succeed.'

    $cancelled = Invoke-RestMethod "$Booking/reservations/$winner/cancel" -Method Post
    $repeatedCancel = Invoke-RestMethod "$Booking/reservations/$winner/cancel" -Method Post
    Assert-True ($cancelled.cancelledAt -and $cancelled.cancelledAt -eq $repeatedCancel.cancelledAt) 'Cancellation must be idempotent.'
    Assert-True (Test-TableAvailable) 'Cancellation must free the table immediately.'

    $journal = "$Notifications/reservations/$winner/notifications"
    Wait-Until {
        (Invoke-RestMethod $journal).Count -ge 2
    } 'Expected creation and cancellation to reach the notifications journal.'
    $events = Invoke-RestMethod $journal
    Assert-True ($events.Count -eq 2 -and $events[0].type -eq 'reservation.created.v1' -and
        $events[1].type -eq 'reservation.cancelled.v1') 'Expected one journal entry per event, in order.'

    "Smoke test passed. Journal: $journal"
} finally {
    $client.Dispose()
    foreach ($id in $ids) {
        Invoke-WebRequest "$Booking/reservations/$id/cancel" -Method Post -SkipHttpErrorCheck | Out-Null
    }
}

