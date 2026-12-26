# Voltage test for the IT8696E and IT8689E

These chips measure voltages in steps of 3 mV, but monitoring programs show steps of 12 mV, because they leave out two bits per voltage. This test checks whether we assign those bits to the right voltages. On an IT8689E all of them are right. For the IT8696E we need somebody who has a board with one.

One of the two versions is enough. If you use Linux, that one is better, because it also tests the changed driver.

- **Time:** up to 30 minutes. It stops earlier when all voltages are settled. You can also stop it yourself with Ctrl+C or by closing the window; the result is kept.
- **Meanwhile:** play a game or run a memory test for about 10 minutes, then leave the PC idle. The voltages have to move a little.
- **What to send back:** the file `volt-bits-….csv`, and the text that the program prints (on Windows it is also saved as `volt-bits-….txt`). The first file has only voltage readings in it. The text also has the name of the board.

## Linux
Build the driver from this branch. This doesn't install it:

```
git clone --single-branch -b it8689-10bit-voltages-test https://github.com/gameshack/it87.git it87-voltage-test
cd it87-voltage-test
make
```

Stop programs that control your fans, because the driver is unloaded for a moment. Then replace the driver and start the test:

```
sudo modprobe -r it87
sudo modprobe hwmon-vid
sudo insmod ./it87.ko
python3 voltage-test/volt_bits.py
```

- If you normally load it87 with options, add them after `insmod ./it87.ko`, for example `ignore_resource_conflict=1`.
- With Secure Boot, the kernel may refuse the module, because it isn't signed.
- The script doesn't need root. It only reads the `in*_input` files of the driver.

To get your normal driver back:

```
sudo rmmod it87
sudo modprobe it87
```

## Windows
1. You need [PawnIO](https://pawnio.eu/). If FanControl or LibreHardwareMonitor works on your PC, you have it already. You also need the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Unpack [volt-bits-windows.zip](volt-bits-windows.zip) and start `volt-bits.exe`. It asks for administrator rights, because it reads the chip directly. It saves the result next to the program.

**What it does on the chip:**

- At the start, LibreHardwareMonitor's own code looks for the chips, as it does in FanControl. This includes a few writes to put the chips into configuration mode and back.
- During the test it reads the voltages several times a second. The only write is the choice of the register bank, which it sets back each time.
- It changes no fan, voltage or limit.

**Source:** [windows/Program.cs](windows/Program.cs). To build it yourself, in the folder `voltage-test`:

```
git clone https://github.com/LibreHardwareMonitor/LibreHardwareMonitor.git
git -C LibreHardwareMonitor checkout 9e2d677
dotnet build windows/volt-bits.csproj -c Release -p:Platform=x64 -p:TargetFrameworks=net10.0 -o out
```

The zip file has the unchanged LibreHardwareMonitorLib of that commit (MPL 2.0) and the libraries it uses.
