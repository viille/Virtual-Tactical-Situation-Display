# KEJO object tester

A trial for the planned KEJO app: it puts a ground vehicle or a boat into MSFS 2024 over SimConnect and removes it again. It needs no add-on in the simulator. It is kept out of the main solution and the VTSD release, and it shares no connection with VTSD.

What to find out: whether the object stands still, sits at the right height on land and on water, and goes away when it is removed. Only the pilot at this computer sees the object.

```bash
dotnet publish src/KejoObjectTester/KejoObjectTester.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/kejo-object-tester
```

Keep `SimConnect.dll` beside the program. Everything that happens is also written to `kejo-object-test.log` there. `Tests/run.sh` runs the program on Linux against a stand-in for SimConnect.
