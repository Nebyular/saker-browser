import Foundation
import Testing
@testable import Saker

struct PageErrorTests {
    private func failure(_ code: Int, _ url: String = "https://example.com/a") -> PageFailure {
        PageFailure.from(NSError(domain: NSURLErrorDomain, code: code,
                                 userInfo: [NSURLErrorFailingURLErrorKey: URL(string: url)!]))
    }

    @Test func commonFailuresGetPlainTitles() {
        #expect(failure(NSURLErrorNotConnectedToInternet).kind == .offline)
        #expect(failure(NSURLErrorCannotFindHost).title == "Saker can't find the server")
        #expect(failure(NSURLErrorCannotFindHost).message.contains("example.com"))
        #expect(failure(NSURLErrorTimedOut).kind == .cannotConnect)
        #expect(failure(NSURLErrorHTTPTooManyRedirects).kind == .redirects)
        #expect(failure(NSURLErrorSecureConnectionFailed).kind == .secureConnection)
        #expect(failure(NSURLErrorTimedOut).detail.contains("NSURLErrorDomain -1001"))
        #expect(failure(NSURLErrorTimedOut).url?.absoluteString == "https://example.com/a")
    }

    @Test func certificateErrorsWithoutACertificateOfferNoBypass() {
        let result = failure(NSURLErrorServerCertificateUntrusted)
        #expect(result.kind == .certificate)
        #expect(result.title == "This connection isn't private")
        #expect(result.certificate == nil)
    }

    @Test func tlsFailuresAreNeverBypassable() {
        #expect(failure(NSURLErrorSecureConnectionFailed).certificate == nil)
        #expect(failure(NSURLErrorClientCertificateRejected).certificate == nil)
    }
}
