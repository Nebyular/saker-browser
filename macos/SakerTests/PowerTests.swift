import Testing
@testable import Saker

struct PowerTests {
    @Test func lowPowerModeSleepsUnusedTabsSooner() {
        #expect(BrowserWindowModel.sleepAfterMinutes(setting: 60, lowPower: false) == 60)
        #expect(BrowserWindowModel.sleepAfterMinutes(setting: 60, lowPower: true) == 5)
        #expect(BrowserWindowModel.sleepAfterMinutes(setting: 15, lowPower: true) == 5)
        // Never stays never, even in Low Power Mode.
        #expect(BrowserWindowModel.sleepAfterMinutes(setting: 0, lowPower: true) == nil)
        #expect(BrowserWindowModel.sleepAfterMinutes(setting: 0, lowPower: false) == nil)
    }
}
