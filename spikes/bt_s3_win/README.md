# Windows S3 probe

Build the probe from this directory. Run the commands below in PowerShell with the Android device paired and the **S3 Bluetooth RFCOMM** server listening. Set `MIMIWIRE_TEST_BT_ADDRESS` locally before running the probe.

```powershell
. ..\..\scripts\env.ps1
dotnet build -c Release -p:Platform=x64
.\bin\x64\Release\net10.0-windows10.0.26100.0\BtS3Probe.exe --help
.\bin\x64\Release\net10.0-windows10.0.26100.0\BtS3Probe.exe --bt-addr $env:MIMIWIRE_TEST_BT_ADDRESS --duration 60 --mode bidirectional --out .\s3_report.json
```

`unidirectional` receives only. `bidirectional` also sends a 280-byte test payload every 20 ms, using a 16-frame queue and a 60 ms deadline. The report measures SDP resolution and connection as one interval, from the Winsock `connect` call. `max_gap_ms` measures the longest interval between two received test frames. Jitter is the absolute deviation of each measured interval from 20 ms. Write-block metrics cover the time to send an entire framed message, including waits for socket writability. Metrics with no samples are null. The EXE uses the installed x64 .NET 10 runtime and the adjacent build outputs.
