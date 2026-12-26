# Changelog

## [2.0.0-preview.2](https://github.com/rosslight/Darp.Ble/compare/v2.0.0-preview.1...v2.0.0-preview.2) (2026-12-26)


### ⚠ BREAKING CHANGES

* Report every failure of an HCI command as a BleException ([#204](https://github.com/rosslight/Darp.Ble/issues/204))
* Report every refused HCI command and use shared ACL buffers ([#197](https://github.com/rosslight/Darp.Ble/issues/197))
* Reject notifications that do not fit and cap values at 512 bytes ([#190](https://github.com/rosslight/Darp.Ble/issues/190))
* Port the Android observer to the driver layer and describe the backends ([#169](https://github.com/rosslight/Darp.Ble/issues/169))
* Port WinRT to the driver layer ([#168](https://github.com/rosslight/Darp.Ble/issues/168))
* Host services with HciHost's peripheral role ([#167](https://github.com/rosslight/Darp.Ble/issues/167))
* Port HciHost's observer, broadcaster and central to the driver layer ([#166](https://github.com/rosslight/Darp.Ble/issues/166))
* Host typed services, state per central and the library contracts ([#164](https://github.com/rosslight/Darp.Ble/issues/164))
* Connect centrals and peripherals ([#162](https://github.com/rosslight/Darp.Ble/issues/162))
* Scan and advertise on the driver layer ([#160](https://github.com/rosslight/Darp.Ble/issues/160))
* Open adapters through BleManager and backend drivers ([#159](https://github.com/rosslight/Darp.Ble/issues/159))

### Features

* Connect centrals and peripherals ([#162](https://github.com/rosslight/Darp.Ble/issues/162)) ([90595c5](https://github.com/rosslight/Darp.Ble/commit/90595c5ea33c98b18b5dff87481a36cd67586747))
* Host services with HciHost's peripheral role ([#167](https://github.com/rosslight/Darp.Ble/issues/167)) ([1262f13](https://github.com/rosslight/Darp.Ble/commit/1262f1326bc2581338c5737c500d28bd4894fec8))
* Host typed services, state per central and the library contracts ([#164](https://github.com/rosslight/Darp.Ble/issues/164)) ([1fe69c5](https://github.com/rosslight/Darp.Ble/commit/1fe69c56eb6340217571e7fadffe614b798e3fff))
* Open adapters through BleManager and backend drivers ([#159](https://github.com/rosslight/Darp.Ble/issues/159)) ([9bfef76](https://github.com/rosslight/Darp.Ble/commit/9bfef7644f3aaaebb75d2b34019cb7fb5c90308d))
* Port HciHost's observer, broadcaster and central to the driver layer ([#166](https://github.com/rosslight/Darp.Ble/issues/166)) ([b359c7c](https://github.com/rosslight/Darp.Ble/commit/b359c7c94f00d93808cd21312a9e95db4bd4c4a3))
* Port the Android observer to the driver layer and describe the backends ([#169](https://github.com/rosslight/Darp.Ble/issues/169)) ([dbcaf1b](https://github.com/rosslight/Darp.Ble/commit/dbcaf1b7f69f190f2a6ab8cac2613ba777ec4a9d))
* Port WinRT to the driver layer ([#168](https://github.com/rosslight/Darp.Ble/issues/168)) ([8797b7c](https://github.com/rosslight/Darp.Ble/commit/8797b7cb4b4ad099e729929da5cf934d2ea8d994))
* Read, write and subscribe to characteristics ([#163](https://github.com/rosslight/Darp.Ble/issues/163)) ([fb92a53](https://github.com/rosslight/Darp.Ble/commit/fb92a5397363d939bb5bec42c84cf1a6fe3ac4ec))
* Reject notifications that do not fit and cap values at 512 bytes ([#190](https://github.com/rosslight/Darp.Ble/issues/190)) ([b7d7bcc](https://github.com/rosslight/Darp.Ble/commit/b7d7bcce2c13c86a7e4166f5195f758dd39b6f07))
* Scan and advertise on the driver layer ([#160](https://github.com/rosslight/Darp.Ble/issues/160)) ([72b3af0](https://github.com/rosslight/Darp.Ble/commit/72b3af000a95fb408433585053040744f1e86c39))
* Trace, measure and catalog the library's operations ([#165](https://github.com/rosslight/Darp.Ble/issues/165)) ([1bf4827](https://github.com/rosslight/Darp.Ble/commit/1bf4827549ec916f84a2a0fe059675802484300b))


### Bug Fixes

* Accept subscription changes while the Windows adapter closes ([#191](https://github.com/rosslight/Darp.Ble/issues/191)) ([4d6a7e5](https://github.com/rosslight/Darp.Ble/commit/4d6a7e55c347b27be35d3007fd120dff431ebd31))
* Answer truncated GATT requests and MTU changes correctly on HCI ([#203](https://github.com/rosslight/Darp.Ble/issues/203)) ([9fb92d4](https://github.com/rosslight/Darp.Ble/commit/9fb92d4feba5ef9ad4f1a7eeefeb625a181ea44e))
* Bound the backlog and the answer time of slow hosted handlers ([#196](https://github.com/rosslight/Darp.Ble/issues/196)) ([014a047](https://github.com/rosslight/Darp.Ble/commit/014a0476767807b42d7f15e5b20b475987445d0d))
* End GATT discovery against peers that answer wrongly and show changed services ([#201](https://github.com/rosslight/Darp.Ble/issues/201)) ([cdd3a99](https://github.com/rosslight/Darp.Ble/commit/cdd3a99f642185277a816415c7e01ff308fe7a8e))
* Follow the MTU a peripheral asks for on HCI links ([#198](https://github.com/rosslight/Darp.Ble/issues/198)) ([635886d](https://github.com/rosslight/Darp.Ble/commit/635886dfa3a570ff9be36ed9b1936c75833eea25))
* Keep advertising sets startable after connections and lost controllers ([#202](https://github.com/rosslight/Darp.Ble/issues/202)) ([f6ee408](https://github.com/rosslight/Darp.Ble/commit/f6ee4082aa760f677fa65d45c1a4c742826ab217))
* Keep HCI disconnects to their own link and report failed ones ([#200](https://github.com/rosslight/Darp.Ble/issues/200)) ([26fffce](https://github.com/rosslight/Darp.Ble/commit/26fffce9ea8afac8b3355101b3621d164efbbf1c))
* Keep one GATT session per central hosted on Windows ([#194](https://github.com/rosslight/Darp.Ble/issues/194)) ([c5ac1c0](https://github.com/rosslight/Darp.Ble/commit/c5ac1c00160c6e9150a4827c117ec82253a0549f))
* Keep the next notification when an enumeration is cancelled ([#193](https://github.com/rosslight/Darp.Ble/issues/193)) ([7360cee](https://github.com/rosslight/Darp.Ble/commit/7360cee72a6b13ce2f13e2fc6201371ce11b68a1))
* Keep the order of requests to services hosted on Windows ([#192](https://github.com/rosslight/Darp.Ble/issues/192)) ([9f644d7](https://github.com/rosslight/Darp.Ble/commit/9f644d71711c6af61e0e5528b4a0980c588d8ee3))
* Receive unusual ACL packets and refuse malformed ATT requests on HCI ([#206](https://github.com/rosslight/Darp.Ble/issues/206)) ([e0b3e36](https://github.com/rosslight/Darp.Ble/commit/e0b3e360d0435e4ae83574267588575810292202))
* Recover from malformed L2CAP frames and answer signalling requests ([#195](https://github.com/rosslight/Darp.Ble/issues/195)) ([140035d](https://github.com/rosslight/Darp.Ble/commit/140035d9c926b1f120169791834c96cb4d4ed1c4))
* Report every failure of an HCI command as a BleException ([#204](https://github.com/rosslight/Darp.Ble/issues/204)) ([bb3ecd9](https://github.com/rosslight/Darp.Ble/commit/bb3ecd9ecca9a0d8c4cb8adb44e23132ba8200f5))
* Report every refused HCI command and use shared ACL buffers ([#197](https://github.com/rosslight/Darp.Ble/issues/197)) ([2016577](https://github.com/rosslight/Darp.Ble/commit/2016577485147846d1e46481a8e1e747880d54ff))

## [2.0.0-preview.1](https://github.com/rosslight/Darp.Ble/compare/v2.0.0-preview...v2.0.0-preview.1) (2026-12-02)


### Features

* Add mac port enumeration ([#179](https://github.com/rosslight/Darp.Ble/issues/179)) ([b838aca](https://github.com/rosslight/Darp.Ble/commit/b838aca0aaf8126e6bb63728cb6ef4f3ca716be8))

## [2.0.0-preview](https://github.com/rosslight/Darp.Ble/compare/v1.10.2...v2.0.0-preview) (2026-10-19)


### ⚠ BREAKING CHANGES

* BleAddressType.RandomStatic, RandomPrivateResolvable, RandomPrivateNonResolvable and ResolvablePrivateAddress are replaced by Random, PublicIdentity, RandomStaticIdentity and RandomUnresolved. BleAddress.CreateRandomAddress always returns the type Random.

### Features

* bump to net 10 ([#124](https://github.com/rosslight/Darp.Ble/issues/124)) ([74445b3](https://github.com/rosslight/Darp.Ble/commit/74445b3ba66cd0e831f72a0b41868d9a9abfe48c))


### Bug Fixes

* Convert UInt48 to ulong without reading past the struct ([#150](https://github.com/rosslight/Darp.Ble/issues/150)) ([0c954fb](https://github.com/rosslight/Darp.Ble/commit/0c954fb3018c9446255ff7416708101538f9c86a))
* Handle truncated and long advertising data sections ([#146](https://github.com/rosslight/Darp.Ble/issues/146)) ([2e82a7c](https://github.com/rosslight/Darp.Ble/commit/2e82a7ced0afdba3b6754ab753d804b396133793))
* Reject a zero length in ATT_READ_BY_GROUP_TYPE_RSP ([#151](https://github.com/rosslight/Darp.Ble/issues/151)) ([37db297](https://github.com/rosslight/Darp.Ble/commit/37db29731936f40662f5660008e5ea26d6b44ba9))
* Reject truncated extended advertising report events ([#147](https://github.com/rosslight/Darp.Ble/issues/147)) ([bd90f47](https://github.com/rosslight/Darp.Ble/commit/bd90f477731c949c647c1ee62963e5d12e9564ea))
* Report valid event types for advertisements on Windows ([#148](https://github.com/rosslight/Darp.Ble/issues/148)) ([7006ae0](https://github.com/rosslight/Darp.Ble/commit/7006ae06bd5c46ef8012a46abdc8baaa02d3a70d))
* Use the HCI address types for BleAddressType ([#149](https://github.com/rosslight/Darp.Ble/issues/149)) ([36d7792](https://github.com/rosslight/Darp.Ble/commit/36d7792108582d3c610003d0e09c86da23d1dfb0))

## [1.10.2](https://github.com/rosslight/Darp.Ble/compare/v1.10.1...v1.10.2) (2026-04-16)


### Bug Fixes

* Properly propagate transport errors ([#110](https://github.com/rosslight/Darp.Ble/issues/110)) ([bbc293b](https://github.com/rosslight/Darp.Ble/commit/bbc293b65df6a91fdb996a9b8d773b9a9a5c2760))
* Throw targeted exceptions if disconnection event occurs ([#108](https://github.com/rosslight/Darp.Ble/issues/108)) ([deb60ca](https://github.com/rosslight/Darp.Ble/commit/deb60ca22568661dafb107875b7e522356f63f71))

## [1.10.1](https://github.com/rosslight/Darp.Ble/compare/v1.10.0...v1.10.1) (2026-01-20)


### Bug Fixes

* Dispose of the crypto transform ([#99](https://github.com/rosslight/Darp.Ble/issues/99)) ([b1f9acf](https://github.com/rosslight/Darp.Ble/commit/b1f9acfa1241528e292a22a0f01f5af1fc9b93b1))
* race conditions in ble observer ([#98](https://github.com/rosslight/Darp.Ble/issues/98)) ([97bd796](https://github.com/rosslight/Darp.Ble/commit/97bd79629826ea2ba4de47886cb5ab24aaef426f))
