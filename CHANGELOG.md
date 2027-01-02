# Changelog

## [2.0.0-preview.3](https://github.com/rosslight/Darp.Ble/compare/v2.0.0-preview.2...v2.0.0-preview.3) (2027-01-02)


### Bug Fixes

* Reject more than 31 bytes of data for a legacy type on every backend ([#304](https://github.com/rosslight/Darp.Ble/issues/304)) ([88afc79](https://github.com/rosslight/Darp.Ble/commit/88afc795cd01f2354985d8addd187494d2fca1f1))

## [2.0.0-preview.2](https://github.com/rosslight/Darp.Ble/compare/v2.0.0-preview.1...v2.0.0-preview.2) (2027-01-02)


### ⚠ BREAKING CHANGES

* A request and a write without response of the same connection have no order unless the app awaits the first before it calls the second.
* Let the hand-off token of a request follow its caller until the end ([#299](https://github.com/rosslight/Darp.Ble/issues/299))
* Tell when the data of an advertisement was cut off ([#294](https://github.com/rosslight/Darp.Ble/issues/294))
* Drop state and failure handling for rare cases in the host ([#257](https://github.com/rosslight/Darp.Ble/issues/257))
* Drop state and failure handling for rare cases in the core ([#256](https://github.com/rosslight/Darp.Ble/issues/256))
* Lose the adapter when a link does not end, instead of trying again ([#255](https://github.com/rosslight/Darp.Ble/issues/255))
* End a link that accepts no data after a fixed 20 s ([#254](https://github.com/rosslight/Darp.Ble/issues/254))
* Report refused advertising and scan settings instead of undoing them ([#253](https://github.com/rosslight/Darp.Ble/issues/253))
* End the adapter when its controller falls silent, and tell the app ([#247](https://github.com/rosslight/Darp.Ble/issues/247))
* Give the end of a link one owner in both roles ([#246](https://github.com/rosslight/Darp.Ble/issues/246))
* Change the state before logging and measuring ([#243](https://github.com/rosslight/Darp.Ble/issues/243))
* Start an advertising set again once no central is connected ([#242](https://github.com/rosslight/Darp.Ble/issues/242))
* Hide the HCI types of Darp.Ble.HciHost ([#241](https://github.com/rosslight/Darp.Ble/issues/241))
* Move the HCI layer into Darp.Ble.HciHost ([#240](https://github.com/rosslight/Darp.Ble/issues/240))
* Open an HCI adapter on a stream the app provides ([#239](https://github.com/rosslight/Darp.Ble/issues/239))
* Throw when the serial transport does not take a packet ([#231](https://github.com/rosslight/Darp.Ble/issues/231))
* Tell the host about a failed transport when its logger throws or its port does not close ([#230](https://github.com/rosslight/Darp.Ble/issues/230))
* Do not send an old link's data to the next peer on its handle ([#227](https://github.com/rosslight/Darp.Ble/issues/227))
* Try again to end a link that stayed up ([#222](https://github.com/rosslight/Darp.Ble/issues/222))
* Give a command that waits for a lost answer its whole timeout ([#219](https://github.com/rosslight/Darp.Ble/issues/219))
* Tell the app how a link really ended ([#221](https://github.com/rosslight/Darp.Ble/issues/221))
* Take back failed attempts to connect and ignore late command answers ([#211](https://github.com/rosslight/Darp.Ble/issues/211))
* Leave scans and advertising sets as they were when a change of settings fails ([#214](https://github.com/rosslight/Darp.Ble/issues/214))
* Keep GATT client objects, streams and answers from mixing up attributes ([#212](https://github.com/rosslight/Darp.Ble/issues/212))
* Complete closing an adapter when the backend fails and keep the first error ([#208](https://github.com/rosslight/Darp.Ble/issues/208))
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
* End the adapter when its controller falls silent, and tell the app ([#247](https://github.com/rosslight/Darp.Ble/issues/247)) ([1133dad](https://github.com/rosslight/Darp.Ble/commit/1133dadeb7a9ef3d6ef7f7c204ad8ea28d81dd17))
* Host services with HciHost's peripheral role ([#167](https://github.com/rosslight/Darp.Ble/issues/167)) ([1262f13](https://github.com/rosslight/Darp.Ble/commit/1262f1326bc2581338c5737c500d28bd4894fec8))
* Host typed services, state per central and the library contracts ([#164](https://github.com/rosslight/Darp.Ble/issues/164)) ([1fe69c5](https://github.com/rosslight/Darp.Ble/commit/1fe69c56eb6340217571e7fadffe614b798e3fff))
* Open adapters through BleManager and backend drivers ([#159](https://github.com/rosslight/Darp.Ble/issues/159)) ([9bfef76](https://github.com/rosslight/Darp.Ble/commit/9bfef7644f3aaaebb75d2b34019cb7fb5c90308d))
* Open an HCI adapter on a stream the app provides ([#239](https://github.com/rosslight/Darp.Ble/issues/239)) ([1dc5927](https://github.com/rosslight/Darp.Ble/commit/1dc5927a33ac9093a72003f4a42231f06073fee5))
* Port HciHost's observer, broadcaster and central to the driver layer ([#166](https://github.com/rosslight/Darp.Ble/issues/166)) ([b359c7c](https://github.com/rosslight/Darp.Ble/commit/b359c7c94f00d93808cd21312a9e95db4bd4c4a3))
* Port the Android observer to the driver layer and describe the backends ([#169](https://github.com/rosslight/Darp.Ble/issues/169)) ([dbcaf1b](https://github.com/rosslight/Darp.Ble/commit/dbcaf1b7f69f190f2a6ab8cac2613ba777ec4a9d))
* Port WinRT to the driver layer ([#168](https://github.com/rosslight/Darp.Ble/issues/168)) ([8797b7c](https://github.com/rosslight/Darp.Ble/commit/8797b7cb4b4ad099e729929da5cf934d2ea8d994))
* Read, write and subscribe to characteristics ([#163](https://github.com/rosslight/Darp.Ble/issues/163)) ([fb92a53](https://github.com/rosslight/Darp.Ble/commit/fb92a5397363d939bb5bec42c84cf1a6fe3ac4ec))
* Reject notifications that do not fit and cap values at 512 bytes ([#190](https://github.com/rosslight/Darp.Ble/issues/190)) ([b7d7bcc](https://github.com/rosslight/Darp.Ble/commit/b7d7bcce2c13c86a7e4166f5195f758dd39b6f07))
* Scan and advertise on the driver layer ([#160](https://github.com/rosslight/Darp.Ble/issues/160)) ([72b3af0](https://github.com/rosslight/Darp.Ble/commit/72b3af000a95fb408433585053040744f1e86c39))
* Tell when the data of an advertisement was cut off ([#294](https://github.com/rosslight/Darp.Ble/issues/294)) ([d5c1bd3](https://github.com/rosslight/Darp.Ble/commit/d5c1bd3d0fcc3835e396509440acc015e3c1ae90))
* Trace, measure and catalog the library's operations ([#165](https://github.com/rosslight/Darp.Ble/issues/165)) ([1bf4827](https://github.com/rosslight/Darp.Ble/commit/1bf4827549ec916f84a2a0fe059675802484300b))


### Bug Fixes

* Accept subscription changes while the Windows adapter closes ([#191](https://github.com/rosslight/Darp.Ble/issues/191)) ([4d6a7e5](https://github.com/rosslight/Darp.Ble/commit/4d6a7e55c347b27be35d3007fd120dff431ebd31))
* Answer truncated GATT requests and MTU changes correctly on HCI ([#203](https://github.com/rosslight/Darp.Ble/issues/203)) ([9fb92d4](https://github.com/rosslight/Darp.Ble/commit/9fb92d4feba5ef9ad4f1a7eeefeb625a181ea44e))
* Assemble L2CAP frames whose first fragment is shorter than the header ([#216](https://github.com/rosslight/Darp.Ble/issues/216)) ([f40ae26](https://github.com/rosslight/Darp.Ble/commit/f40ae26a8a14372432f9f2000c6d0dd94e1fc9af))
* Bound the backlog and the answer time of slow hosted handlers ([#196](https://github.com/rosslight/Darp.Ble/issues/196)) ([014a047](https://github.com/rosslight/Darp.Ble/commit/014a0476767807b42d7f15e5b20b475987445d0d))
* Bring links up from the first connection event and keep data that arrives before its link ([#226](https://github.com/rosslight/Darp.Ble/issues/226)) ([b7c87f2](https://github.com/rosslight/Darp.Ble/commit/b7c87f268b18b07811ed94a1c0821221dcdd8f22))
* Cancel the handlers of a central before its loss is told ([#277](https://github.com/rosslight/Darp.Ble/issues/277)) ([b2a027e](https://github.com/rosslight/Darp.Ble/commit/b2a027ef81be4625e18a0158682bcbf06906ebd1))
* Change the state before logging and measuring ([#243](https://github.com/rosslight/Darp.Ble/issues/243)) ([0b968b7](https://github.com/rosslight/Darp.Ble/commit/0b968b78a70e76b26bd2059671bf7d15841de0c4))
* Close adapters completely and quickly whatever the app, a peer or the controller does ([#215](https://github.com/rosslight/Darp.Ble/issues/215)) ([a7a7f66](https://github.com/rosslight/Darp.Ble/commit/a7a7f664d80604e2ed493755040488e993deca25))
* Compare UInt48 values by their most significant byte first ([#284](https://github.com/rosslight/Darp.Ble/issues/284)) ([8c8bbda](https://github.com/rosslight/Darp.Ble/commit/8c8bbdacd06ac577421c03477df9104088cb6e5b))
* Complete closing an adapter when the backend fails and keep the first error ([#208](https://github.com/rosslight/Darp.Ble/issues/208)) ([b0bc604](https://github.com/rosslight/Darp.Ble/commit/b0bc6040dc1186d60d2ec34d6d03f4f0fdeea5e5))
* Decide an ATT timeout once and end streams before requests ([#244](https://github.com/rosslight/Darp.Ble/issues/244)) ([0898bee](https://github.com/rosslight/Darp.Ble/commit/0898bee3f8003190b8e1a21f458c8a16827ef570))
* Do not send a waiting notification once the central turned them off ([#225](https://github.com/rosslight/Darp.Ble/issues/225)) ([57f6e56](https://github.com/rosslight/Darp.Ble/commit/57f6e5637dabf4b4611933e9e0d30b6986a2c155))
* Do not send an old link's data to the next peer on its handle ([#227](https://github.com/rosslight/Darp.Ble/issues/227)) ([cc913f9](https://github.com/rosslight/Darp.Ble/commit/cc913f92f0a4ff92cc56a9fb17d954a2381c7a94))
* Do not take an attribute for the one that had its handle before on Windows ([#245](https://github.com/rosslight/Darp.Ble/issues/245)) ([51b7b49](https://github.com/rosslight/Darp.Ble/commit/51b7b495e7b2ee98fefa5d4ca54dd465e3b9f999))
* End a link that accepts no data after a fixed 20 s ([#254](https://github.com/rosslight/Darp.Ble/issues/254)) ([ea9b812](https://github.com/rosslight/Darp.Ble/commit/ea9b812d4df84f4a9ca14364956bf7796227fe32))
* End a stalled link that keeps the others from sending on HCI ([#213](https://github.com/rosslight/Darp.Ble/issues/213)) ([0b474b2](https://github.com/rosslight/Darp.Ble/commit/0b474b28d3ea14874641528d28b047b7db93ba99))
* End GATT discovery against peers that answer wrongly and show changed services ([#201](https://github.com/rosslight/Darp.Ble/issues/201)) ([cdd3a99](https://github.com/rosslight/Darp.Ble/commit/cdd3a99f642185277a816415c7e01ff308fe7a8e))
* End the serial transport's send loop by completing its queue ([#238](https://github.com/rosslight/Darp.Ble/issues/238)) ([9e152b3](https://github.com/rosslight/Darp.Ble/commit/9e152b304da98b0adf9b90f9567f481f8e430eb5))
* Follow the MTU a peripheral asks for on HCI links ([#198](https://github.com/rosslight/Darp.Ble/issues/198)) ([635886d](https://github.com/rosslight/Darp.Ble/commit/635886dfa3a570ff9be36ed9b1936c75833eea25))
* Give a cancelled call the caller's token ([#218](https://github.com/rosslight/Darp.Ble/issues/218)) ([4284e39](https://github.com/rosslight/Darp.Ble/commit/4284e399b091fc79d52e6019a2de65744d5c90c3))
* Give a command that waits for a lost answer its whole timeout ([#219](https://github.com/rosslight/Darp.Ble/issues/219)) ([2902bd9](https://github.com/rosslight/Darp.Ble/commit/2902bd9f591c79bcc5f6466a7c3384285f0b29b2))
* Give the end of a link one owner in both roles ([#246](https://github.com/rosslight/Darp.Ble/issues/246)) ([0866941](https://github.com/rosslight/Darp.Ble/commit/08669419e4815010974d384081a6295b8acbef3c))
* Keep a removed characteristic from writing to what took its handle ([#273](https://github.com/rosslight/Darp.Ble/issues/273)) ([8b9092c](https://github.com/rosslight/Darp.Ble/commit/8b9092c82ef71a37c69041c04e74ed6e1f028246))
* Keep advertising sets startable after connections and lost controllers ([#202](https://github.com/rosslight/Darp.Ble/issues/202)) ([f6ee408](https://github.com/rosslight/Darp.Ble/commit/f6ee4082aa760f677fa65d45c1a4c742826ab217))
* Keep GATT client objects, streams and answers from mixing up attributes ([#212](https://github.com/rosslight/Darp.Ble/issues/212)) ([982db72](https://github.com/rosslight/Darp.Ble/commit/982db7255cc5504a25860760d8ad956e24ed0314))
* Keep HCI disconnects to their own link and report failed ones ([#200](https://github.com/rosslight/Darp.Ble/issues/200)) ([26fffce](https://github.com/rosslight/Darp.Ble/commit/26fffce9ea8afac8b3355101b3621d164efbbf1c))
* Keep one GATT session per central hosted on Windows ([#194](https://github.com/rosslight/Darp.Ble/issues/194)) ([c5ac1c0](https://github.com/rosslight/Darp.Ble/commit/c5ac1c00160c6e9150a4827c117ec82253a0549f))
* Keep peer addresses out of logs and spans ([#281](https://github.com/rosslight/Darp.Ble/issues/281)) ([c69d75e](https://github.com/rosslight/Darp.Ble/commit/c69d75efe7bf7ad7cbdeb30ab3038dce74915040))
* Keep the controller's room for commands ([#223](https://github.com/rosslight/Darp.Ble/issues/223)) ([bbdf1e9](https://github.com/rosslight/Darp.Ble/commit/bbdf1e9280fdc3dfa1e0cfeb1352e9b0d058c630))
* Keep the next notification when an enumeration is cancelled ([#193](https://github.com/rosslight/Darp.Ble/issues/193)) ([7360cee](https://github.com/rosslight/Darp.Ble/commit/7360cee72a6b13ce2f13e2fc6201371ce11b68a1))
* Keep the order of requests to services hosted on Windows ([#192](https://github.com/rosslight/Darp.Ble/issues/192)) ([9f644d7](https://github.com/rosslight/Darp.Ble/commit/9f644d71711c6af61e0e5528b4a0980c588d8ee3))
* Keep the random address the controller took last ([#275](https://github.com/rosslight/Darp.Ble/issues/275)) ([e71fc09](https://github.com/rosslight/Darp.Ble/commit/e71fc0947d731ffb31abfbb2c4f9c19b07432b14))
* Keep track of advertising sets the controller may still hold ([#210](https://github.com/rosslight/Darp.Ble/issues/210)) ([fd22eb6](https://github.com/rosslight/Darp.Ble/commit/fd22eb6aacdeffa4922e2876913e117d9757cce9))
* Leave scans and advertising sets as they were when a change of settings fails ([#214](https://github.com/rosslight/Darp.Ble/issues/214)) ([e39fe56](https://github.com/rosslight/Darp.Ble/commit/e39fe564539363a344d831b154607fe65c4e35f6))
* Let a link that times out end for one reason ([#278](https://github.com/rosslight/Darp.Ble/issues/278)) ([b0746e3](https://github.com/rosslight/Darp.Ble/commit/b0746e37a4fc0e8d1739dcf1c99c223bb738dd43))
* Let the caller of a cancelled operation go on outside the cancellation ([#298](https://github.com/rosslight/Darp.Ble/issues/298)) ([5d2fa7f](https://github.com/rosslight/Darp.Ble/commit/5d2fa7f0ac82aa0d09c19e01716c767062825ab1))
* Log a failed radio scan once ([#269](https://github.com/rosslight/Darp.Ble/issues/269)) ([3de254b](https://github.com/rosslight/Darp.Ble/commit/3de254ba8be0f1ba4dbbd2dce64534488b97c83b))
* Lose the adapter when a link does not end, instead of trying again ([#255](https://github.com/rosslight/Darp.Ble/issues/255)) ([ca9e9e2](https://github.com/rosslight/Darp.Ble/commit/ca9e9e2daf3cf5dd2b1e494aff0ed0dfec495074))
* **mock:** Let a set report that it stopped before its central leaves ([#279](https://github.com/rosslight/Darp.Ble/issues/279)) ([895f313](https://github.com/rosslight/Darp.Ble/commit/895f313f4cac85f30789850846be662139458cfd))
* Read whole values and leave no unobserved exceptions in the GATT client ([#207](https://github.com/rosslight/Darp.Ble/issues/207)) ([d13cf37](https://github.com/rosslight/Darp.Ble/commit/d13cf373da61cd5b02d0d3835585d30d9e07df47))
* Receive unusual ACL packets and refuse malformed ATT requests on HCI ([#206](https://github.com/rosslight/Darp.Ble/issues/206)) ([e0b3e36](https://github.com/rosslight/Darp.Ble/commit/e0b3e360d0435e4ae83574267588575810292202))
* Recover from malformed L2CAP frames and answer signalling requests ([#195](https://github.com/rosslight/Darp.Ble/issues/195)) ([140035d](https://github.com/rosslight/Darp.Ble/commit/140035d9c926b1f120169791834c96cb4d4ed1c4))
* Refuse every request once an app can see that the link is lost ([#261](https://github.com/rosslight/Darp.Ble/issues/261)) ([644460d](https://github.com/rosslight/Darp.Ble/commit/644460dd6bacc8e90f15cb64d1b8f963f5bfa171))
* Reject advertising data sections longer than 254 bytes ([#285](https://github.com/rosslight/Darp.Ble/issues/285)) ([6387169](https://github.com/rosslight/Darp.Ble/commit/6387169f4556bc4b864979550fcdf3be775442e1))
* Release what a failed controller or connection attempt leaves behind ([#209](https://github.com/rosslight/Darp.Ble/issues/209)) ([0af5c1c](https://github.com/rosslight/Darp.Ble/commit/0af5c1c81cc6527f0d1c4b7f8768ce422e10fb09))
* Release what Windows creates for a cancelled connect ([#267](https://github.com/rosslight/Darp.Ble/issues/267)) ([5c9c3da](https://github.com/rosslight/Darp.Ble/commit/5c9c3da7d17f402bb289ae657e37053183b2ce57))
* Report a cancelled request as cancelled, also when its answer is already there ([#260](https://github.com/rosslight/Darp.Ble/issues/260)) ([f493033](https://github.com/rosslight/Darp.Ble/commit/f49303371e81d2b83e8f0e78ea323cc96cdc9e15))
* Report a connect the app gave up as such, also when its setup failed ([#262](https://github.com/rosslight/Darp.Ble/issues/262)) ([253edde](https://github.com/rosslight/Darp.Ble/commit/253eddea64f7ea58dec53f5ace81cf0634002545))
* Report every failure of an HCI command as a BleException ([#204](https://github.com/rosslight/Darp.Ble/issues/204)) ([bb3ecd9](https://github.com/rosslight/Darp.Ble/commit/bb3ecd9ecca9a0d8c4cb8adb44e23132ba8200f5))
* Report every refused HCI command and use shared ACL buffers ([#197](https://github.com/rosslight/Darp.Ble/issues/197)) ([2016577](https://github.com/rosslight/Darp.Ble/commit/2016577485147846d1e46481a8e1e747880d54ff))
* Report refused advertising and scan settings instead of undoing them ([#253](https://github.com/rosslight/Darp.Ble/issues/253)) ([62c32d9](https://github.com/rosslight/Darp.Ble/commit/62c32d9cc36fd5138ffe9cf8678e61d1796554d0))
* Report the end of the connection to a notification that the closing adapter overtakes ([#263](https://github.com/rosslight/Darp.Ble/issues/263)) ([567dcd1](https://github.com/rosslight/Darp.Ble/commit/567dcd16065cc9ac64fa709b87f49128fdae8fc6))
* Send no Service Changed indication after the central turned them off ([#274](https://github.com/rosslight/Darp.Ble/issues/274)) ([0f892f6](https://github.com/rosslight/Darp.Ble/commit/0f892f6cdd89f332ce1077a03abcfa03060bb0f2))
* Start an advertising set again once no central is connected ([#242](https://github.com/rosslight/Darp.Ble/issues/242)) ([a4abc8e](https://github.com/rosslight/Darp.Ble/commit/a4abc8eef32c6ccdecdf80fd1963edc87132206a))
* Take back failed attempts to connect and ignore late command answers ([#211](https://github.com/rosslight/Darp.Ble/issues/211)) ([a348e37](https://github.com/rosslight/Darp.Ble/commit/a348e372124d742c51ea8f8cf05eb5b3bc04ad31))
* Tell a new link on a known handle from a repeated report ([#224](https://github.com/rosslight/Darp.Ble/issues/224)) ([525ca6a](https://github.com/rosslight/Darp.Ble/commit/525ca6af61f40d7d49a086f7d03f5a27fcea90cf))
* Tell the app how a link really ended ([#221](https://github.com/rosslight/Darp.Ble/issues/221)) ([8db6e87](https://github.com/rosslight/Darp.Ble/commit/8db6e87e029b7aa0897e1e1b14f53f30f0b15225))
* Tell the host about a failed transport when its logger throws or its port does not close ([#230](https://github.com/rosslight/Darp.Ble/issues/230)) ([e06828e](https://github.com/rosslight/Darp.Ble/commit/e06828e5b3082822f8ff4ea19a193ccfda3d0c8d))
* Throw when the serial transport does not take a packet ([#231](https://github.com/rosslight/Darp.Ble/issues/231)) ([28907b0](https://github.com/rosslight/Darp.Ble/commit/28907b003762dc649ab0c357ffc15d5fe8a40c1a))
* Try again to end a link that stayed up ([#222](https://github.com/rosslight/Darp.Ble/issues/222)) ([e76e58b](https://github.com/rosslight/Darp.Ble/commit/e76e58b254a6295158579868c00ab6b44fd09740))
* Use what a new discovery returns after the peer changed its services on Windows ([#266](https://github.com/rosslight/Darp.Ble/issues/266)) ([6f8d0b0](https://github.com/rosslight/Darp.Ble/commit/6f8d0b0655330faadd798b1c360f6f4f8402c80f))


### Performance Improvements

* Do not read what nothing uses while an adapter opens ([#251](https://github.com/rosslight/Darp.Ble/issues/251)) ([6d41b3b](https://github.com/rosslight/Darp.Ble/commit/6d41b3b67918be8cc08ec730f838ebeeecc24f8e))
* Pass on a frame that came in one packet without copying it ([#272](https://github.com/rosslight/Darp.Ble/issues/272)) ([c48a09f](https://github.com/rosslight/Darp.Ble/commit/c48a09fe5953bc3bae5a8fe1690bd45ce7c44a46))
* Prepare the log of a packet only when it is written ([#271](https://github.com/rosslight/Darp.Ble/issues/271)) ([cc6e9c9](https://github.com/rosslight/Darp.Ble/commit/cc6e9c92bf3ccbbe2a720ccb5d946a3543884763))
* Read all bytes the serial port has at once ([#229](https://github.com/rosslight/Darp.Ble/issues/229)) ([809b55b](https://github.com/rosslight/Darp.Ble/commit/809b55bd5eca8e3e8cea65015d5aa04c9cc3395c))


### Code Refactoring

* Drop state and failure handling for rare cases in the core ([#256](https://github.com/rosslight/Darp.Ble/issues/256)) ([f8fd593](https://github.com/rosslight/Darp.Ble/commit/f8fd593fd702647e78dee8981817fa9501c2677d))
* Drop state and failure handling for rare cases in the host ([#257](https://github.com/rosslight/Darp.Ble/issues/257)) ([a0a6b7b](https://github.com/rosslight/Darp.Ble/commit/a0a6b7ba43cc2bcbbd470284ce8755622e4335e9))
* Hide the HCI types of Darp.Ble.HciHost ([#241](https://github.com/rosslight/Darp.Ble/issues/241)) ([46e1f7c](https://github.com/rosslight/Darp.Ble/commit/46e1f7c08ec1e96854b3c62414215f2a19013b5a))
* Let the hand-off token of a request follow its caller until the end ([#299](https://github.com/rosslight/Darp.Ble/issues/299)) ([491883c](https://github.com/rosslight/Darp.Ble/commit/491883c1f29b538cd9569eecf8b0e4bc3c826c9d))
* Let writes without response wait apart from requests ([#301](https://github.com/rosslight/Darp.Ble/issues/301)) ([4181f1d](https://github.com/rosslight/Darp.Ble/commit/4181f1de0c812b8b3a7ec228b8ddbb9f089272ac))
* Move the HCI layer into Darp.Ble.HciHost ([#240](https://github.com/rosslight/Darp.Ble/issues/240)) ([e5add3f](https://github.com/rosslight/Darp.Ble/commit/e5add3f5fe5c889d74e0c466e7d8b773dfe2037c))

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
