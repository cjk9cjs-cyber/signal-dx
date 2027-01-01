using SignalDx.Audio;
using Xunit;

namespace SignalDx.Tests;

public class AudioDeviceRestoreTests
{
    static readonly AudioDeviceRestore.Device RealtekSpeaker =
        new("Speaker (Realtek(R) Audio)", "{realtek-out}");
    static readonly AudioDeviceRestore.Device UsbSpeaker =
        new("Speakers (USB Audio Device)", "{usb-out}");
    static readonly AudioDeviceRestore.Device RealtekMic =
        new("Microphone Array (Realtek(R) Audio)", "{realtek-in}");
    static readonly AudioDeviceRestore.Device UsbMic =
        new("Microphone (USB Audio Device)", "{usb-in}");

    static readonly AudioDeviceRestore.SavedChoice SavedUsbOut =
        new("Speakers (USB Audio Device)", "{usb-out}", Index: 1);
    static readonly AudioDeviceRestore.SavedChoice SavedUsbIn =
        new("Microphone (USB Audio Device)", "{usb-in}", Index: 0);

    [Fact]
    public void SavedUsbNameAndId_WinOverStaleIndex()
    {
        // After restart the USB endpoint can move from index 1 to index 0.
        AudioDeviceRestore.Device[] devices = [UsbSpeaker, RealtekSpeaker];

        var restore = AudioDeviceRestore.Restore(devices, SavedUsbOut);

        Assert.True(restore.FoundSaved);
        Assert.Equal(0, restore.LiveIndex);
        Assert.Equal(UsbSpeaker.Name, restore.Name);
        Assert.Equal(UsbSpeaker.Id, restore.Id);
        Assert.Equal(0, restore.IndexToPersist);
    }

    [Fact]
    public void SavedUsbId_WinsEvenWhenFriendlyNameChanged()
    {
        var renamed = new AudioDeviceRestore.Device("Speakers (USB Audio Device) (2)", "{usb-out}");
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker, renamed];

        var restore = AudioDeviceRestore.Restore(devices, SavedUsbOut);

        Assert.True(restore.FoundSaved);
        Assert.Equal(1, restore.LiveIndex);
        Assert.Equal(renamed.Name, restore.Name);
        Assert.Equal("{usb-out}", restore.Id);
    }

    [Fact]
    public void SavedUsbName_WinsWhenIdWasNotStored()
    {
        var saved = new AudioDeviceRestore.SavedChoice("Speakers (USB Audio Device)", "", Index: 0);
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker, UsbSpeaker];

        var restore = AudioDeviceRestore.Restore(devices, saved);

        Assert.True(restore.FoundSaved);
        Assert.Equal(1, restore.LiveIndex);
        Assert.Equal(UsbSpeaker.Name, restore.Name);
        Assert.Equal(UsbSpeaker.Id, restore.Id);
    }

    [Fact]
    public void MissingUsbOutput_DoesNotPersistComputerSpeakers()
    {
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker];

        var restore = AudioDeviceRestore.Restore(devices, SavedUsbOut);

        Assert.False(restore.FoundSaved);
        Assert.False(restore.ShouldUpdateStoredChoice);
        Assert.True(restore.HasSavedPreference);
        Assert.Equal(SavedUsbOut.Name, restore.Name);
        Assert.Equal(SavedUsbOut.Id, restore.Id);
        Assert.Equal(SavedUsbOut.Index, restore.IndexToPersist);
        Assert.Equal(0, restore.LiveIndex);
        Assert.NotEqual(RealtekSpeaker.Name, restore.Name);
        Assert.NotEqual(RealtekSpeaker.Id, restore.Id);
    }

    [Fact]
    public void MissingUsbInput_DoesNotPersistComputerMic()
    {
        AudioDeviceRestore.Device[] devices = [RealtekMic];

        var restore = AudioDeviceRestore.Restore(devices, SavedUsbIn);

        Assert.False(restore.FoundSaved);
        Assert.Equal(SavedUsbIn.Name, restore.Name);
        Assert.Equal(SavedUsbIn.Id, restore.Id);
        Assert.Equal(SavedUsbIn.Index, restore.IndexToPersist);
        Assert.NotEqual(RealtekMic.Name, restore.Name);
    }

    [Fact]
    public void PartialMatch_DoesNotTreatRealtekSpeakerAsUsbSpeakers()
    {
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker];

        int match = AudioDeviceRestore.FindMatch(devices, SavedUsbOut);

        Assert.Equal(-1, match);
    }

    [Fact]
    public void UniqueSuffix_MatchesWindowsRenamedUsbSpeakers()
    {
        var renamed = new AudioDeviceRestore.Device("Speakers (USB Audio Device) (2)", "{usb-out-new}");
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker, renamed];
        var saved = new AudioDeviceRestore.SavedChoice("Speakers (USB Audio Device)", "{usb-out-old}", Index: 1);

        var restore = AudioDeviceRestore.Restore(devices, saved);

        Assert.True(restore.FoundSaved);
        Assert.Equal(1, restore.LiveIndex);
        Assert.Equal(renamed.Name, restore.Name);
        Assert.Equal(renamed.Id, restore.Id);
    }

    [Fact]
    public void DisplayName_KeepsSavedUsbChoiceWhenMissing()
    {
        string[] names = [RealtekSpeaker.Name];
        var restore = AudioDeviceRestore.Restore(
            [RealtekSpeaker],
            SavedUsbOut);

        string display = AudioDeviceRestore.DisplayName(names, SavedUsbOut, restore);

        Assert.Equal(SavedUsbOut.Name, display);
    }

    [Fact]
    public void NoSavedPreference_UsesIndexThenFirstDevice()
    {
        AudioDeviceRestore.Device[] devices = [RealtekSpeaker, UsbSpeaker];
        var saved = new AudioDeviceRestore.SavedChoice("", "", Index: 1);

        var restore = AudioDeviceRestore.Restore(devices, saved);

        Assert.True(restore.FoundSaved);
        Assert.Equal(1, restore.LiveIndex);
        Assert.Equal(UsbSpeaker.Name, restore.Name);
    }
}
