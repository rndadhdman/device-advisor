namespace DeviceAdvisor.Services.Drivers.Sources;

/// <summary>
/// Trimmed real samples for <see cref="LenovoSource.SelfCheck"/>: 21KC_Win11.xml (ThinkPad X1 Carbon Gen 12; 3 of 50
/// packages) and three package descriptors from download.lenovo.com — the Intel AX211/BE200 WLAN driver, the
/// ThinkPad BIOS 1.51 and an IdeaPad (consumer) BIOS — with the XML signatures removed and the long BIOS level lists
/// shortened.
/// </summary>
internal static class LenovoFixture
{
    internal const string Catalog = """
<?xml version="1.0" encoding="utf-8"?><packages count="3">
  <package>
    <location>https://download.lenovo.com/pccbbs/mobiles/n3yuj24w_2_.xml</location>
    <category>BIOS UEFI</category>
    <oslangs></oslangs>
    <checksum type="sha256">218b5a05c479d6344b63a6f9dc05334dc208c34f51255230fae20db68aef9679</checksum>
  </package>
  <package>
    <location>https://download.lenovo.com/pccbbs/mobiles/nzbwl13w_2_.xml</location>
    <category>Networking Wireless LAN</category>
    <oslangs></oslangs>
    <checksum type="sha256">9c54e62f99b69db8a757a0a50f151d8ede1fca097dec77fbbb6799eb25ebd968</checksum>
  </package>
  <package>
    <location>https://download.lenovo.com/pccbbs/mobiles/fwnva70_2_.xml</location>
    <category>Storage</category>
    <oslangs></oslangs>
    <checksum type="sha256">fe234069ddfd7daf979cf0ab6fda906d12f51f0bd837ed6ddeb8daab384e01c5</checksum>
  </package>
</packages>
""";

    internal const string WlanDriver = """
<?xml version="1.0" encoding="utf-8"?>
<Package name="WLAN_NZBWL" id="nzbwl13w" version="24.70.0.3" hide="False" pcdDescriptor="0230">
  <Title default="EN">
    <Desc id="EN">Intel AX211/BE200 Wireless LAN Driver - 10 (21H2 or Later)/11 (22H2 or Later)</Desc>
  </Title>
  <DetectVersion type="Inf">
    <_PnPID><![CDATA[PCI\VEN_8086&DEV_272B&SUBSYS_00F08086]]></_PnPID>
    <_PnPID><![CDATA[PCI\VEN_8086&DEV_7E40&SUBSYS_00908086]]></_PnPID>
  </DetectVersion>
  <Summary default="EN" />
  <Severity type="1" />
  <SeverityOverride type="2">
    <Not>
      <_Driver>
        <HardwareID><![CDATA[PCI\VEN_8086&DEV_7E40&SUBSYS_00908086]]></HardwareID>
        <HardwareID><![CDATA[PCI\VEN_8086&DEV_272B&SUBSYS_00F08086]]></HardwareID>
        <Version>0.1^</Version>
      </_Driver>
    </Not>
  </SeverityOverride>
  <Vendor>Lenovo</Vendor>
  <ExtractCommand>nzbwl13w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT="YES"</ExtractCommand>
  <ReleaseDate>2026-10-12</ReleaseDate>
  <DiskSpaceNeeded>172365371</DiskSpaceNeeded>
  <Reboot type="0" />
  <Brand type="2" />
  <PackageType type="2" />
  <Install rc="0,259,3010" type="cmd" default="EN">
    <Cmdline id="EN">%PACKAGEPATH%\nzbwl13w.exe /verysilent /DIR=%PACKAGEPATH%\TMP</Cmdline>
  </Install>
  <ManualInstall type="cmd" default="EN">
    <Cmdline id="EN">%PACKAGEPATH%\nzbwl13w.exe</Cmdline>
  </ManualInstall>
  <Uninstall />
  <DetectInstall>
    <_Driver>
      <HardwareID><![CDATA[PCI\VEN_8086&DEV_7E40&SUBSYS_00908086]]></HardwareID>
      <HardwareID><![CDATA[PCI\VEN_8086&DEV_272B&SUBSYS_00F08086]]></HardwareID>
      <Date>2026-07-29</Date>
      <Version>24.70.0.3^</Version>
    </_Driver>
  </DetectInstall>
  <Dependencies>
    <And>
      <_Bios>
        <Level>*</Level>
        <Level>N3YET*</Level>
      </_Bios>
      <Or>
        <And>
          <_OS>
            <OS>WIN10</OS>
            <OS>WIN10.*</OS>
          </_OS>
          <_CPUAddressWidth>
            <AddressWidth>64</AddressWidth>
          </_CPUAddressWidth>
          <_WindowsBuildVersion>
            <Version>19044^</Version>
          </_WindowsBuildVersion>
        </And>
        <And>
          <_OS>
            <OS>WIN11</OS>
          </_OS>
          <_WindowsBuildVersion>
            <Version>22621^</Version>
          </_WindowsBuildVersion>
        </And>
      </Or>
      <Or>
        <_PnPID><![CDATA[PCI\VEN_8086&DEV_7E40&SUBSYS_00908086]]></_PnPID>
        <_PnPID><![CDATA[PCI\VEN_8086&DEV_272B&SUBSYS_00F08086]]></_PnPID>
      </Or>
    </And>
  </Dependencies>
  <Files>
    <Installer>
      <File>
        <Name>nzbwl13w.exe</Name>
        <CRC>84B9108447EA2EDDEE802F9BC933558CA78D5DF6C5AB88CE1B1D27112EAC25AE</CRC>
        <Size>16970384</Size>
      </File>
    </Installer>
    <Readme default="EN">
      <File id="EN">
        <Name>nzbwl13w.html</Name>
        <CRC>6237ED164F303FF6062488E65DDD9E458E45951780D719743119E5AAC08BAE48</CRC>
        <Size>62252</Size>
      </File>
    </Readme>
  </Files>
<SigningTime>2026/10/13 01:27:43</SigningTime></Package>
""";

    internal const string ThinkPadBios = """
<?xml version="1.0" encoding="utf-8"?>
<Package name="BIOS_N3YUJ" id="n3yuj24w" version="1.51" hide="False" pcdDescriptor="0230">
  <Title default="EN">
    <Desc id="EN">BIOS Update Utility - 10/11</Desc>
  </Title>
  <DetectVersion type="File" show="False">
    <File>%WINDOWS%\explorer.exe</File>
  </DetectVersion>
  <Summary default="EN" />
  <Severity type="1" />
  <Vendor>Lenovo</Vendor>
  <ExtractCommand>n3yuj24w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT="YES"</ExtractCommand>
  <ReleaseDate>2026-10-12</ReleaseDate>
  <DiskSpaceNeeded>88839524</DiskSpaceNeeded>
  <Reboot type="5" />
  <Brand type="2" />
  <PackageType type="3" />
  <Install rc="0,1" rccancel="-1,-10" type="cmd" default="EN">
    <Cmdline id="EN">%PACKAGEPATH%\winuptp.exe -s -f</Cmdline>
  </Install>
  <Uninstall />
  <DetectInstall>
    <_Bios>
      <Level>N3YET86*</Level>
    </_Bios>
  </DetectInstall>
  <Dependencies>
    <And>
      <Or>
        <And>
          <_OS>
            <OS>WIN10</OS>
            <OS>WIN10.*</OS>
          </_OS>
          <_CPUAddressWidth>
            <AddressWidth>64</AddressWidth>
          </_CPUAddressWidth>
        </And>
        <And>
          <_OS>
            <OS>WIN11</OS>
          </_OS>
        </And>
      </Or>
      <_Bios>
        <Level>N3YET84*</Level>
        <Level>N3YET85*</Level>
      </_Bios>
    </And>
  </Dependencies>
  <Files>
    <Installer>
      <File>
        <Name>n3yuj24w.exe</Name>
        <CRC>3C70E6751080B0AF6716E38F65140AF519C1450B894A17F3671D40BDB16E8B42</CRC>
        <Size>17718712</Size>
      </File>
    </Installer>
  </Files>
</Package>
""";

    internal const string ConsumerBios = """
<?xml version="1.0" encoding="utf-8"?>
<?pcdDescriptor version="0230"?>
<Package name="BIOS_HHCN" id="hhcn37ww" version="HHCN37WW" hide="False">
  <Title default="EN">
    <Desc id="EN">BIOS Update Utility - 10/11</Desc>
  </Title>
  <DetectVersion type="File" show="False">
    <File>%WINDOWS%\explorer.exe</File>
  </DetectVersion>
  <Summary default="EN" />
  <Severity type="2" />
  <Vendor>Lenovo</Vendor>
  <ReleaseDate>2024-04-07</ReleaseDate>
  <DiskSpaceNeeded>14999027</DiskSpaceNeeded>
  <Reboot type="5" />
  <Brand type="3" />
  <PackageType type="3" />
  <Install rc="0,1073807364" rccancel="259,-1,-10" type="cmd" default="EN">
    <Cmdline id="EN">%PACKAGEPATH%\HHCN37WW.exe /verysilent /PARAM="-s"</Cmdline>
  </Install>
  <Uninstall />
  <DetectInstall>
    <_Bios>
      <Level>HHCN37*</Level>
    </_Bios>
  </DetectInstall>
  <Dependencies>
    <And>
      <_Bios>
        <Level>HHCN36W*</Level>
        <Level>HHCN32W*</Level>
      </_Bios>
    </And>
  </Dependencies>
  <Files>
    <Installer>
      <File>
        <Name>hhcn37ww.exe</Name>
        <CRC>6A90AF179B7E073A7AAF6D7422FBA060FA5B3F23E08209AD9543F549B506BB0F</CRC>
        <Size>7467712</Size>
      </File>
    </Installer>
    <Readme default="EN">
      <File id="EN">
        <Name>hhcn37ww.txt</Name>
        <CRC>97B0280FE850F3C064A2B8139C1EA6FB287E428CEFC7B8A51E3EA83A5D6CDA00</CRC>
        <Size>37778</Size>
      </File>
    </Readme>
  </Files>
</Package>
""";
}
