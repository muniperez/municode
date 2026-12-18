// SPDX-License-Identifier: MPL-2.0

import Foundation
import Testing
@testable import MunicodeCore

private struct StubResponse: Sendable {
    var status: Int
    var headers: [String: String] = [:]
    var data = Data()
}

private enum StubError: Error, Sendable {
    case missingHandler
    case invalidResponse
}

private final class StubURLProtocol: URLProtocol, @unchecked Sendable {
    typealias Handler = @Sendable (URLRequest) throws -> StubResponse

    private static let handlers = LockedValue<[String: Handler]>([:])

    static func register(host: String, handler: @escaping Handler) {
        handlers.mutate { $0[host] = handler }
    }

    static func unregister(host: String) {
        handlers.mutate { $0[host] = nil }
    }

    override class func canInit(with request: URLRequest) -> Bool {
        request.url?.host != nil
    }

    override class func canonicalRequest(for request: URLRequest) -> URLRequest {
        request
    }

    override func startLoading() {
        do {
            guard let url = request.url, let host = url.host,
                  let handler = Self.handlers.get()[host] else {
                throw StubError.missingHandler
            }
            let result = try handler(request)
            guard let response = HTTPURLResponse(
                url: url, statusCode: result.status, httpVersion: "HTTP/1.1",
                headerFields: result.headers
            ) else {
                throw StubError.invalidResponse
            }
            client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: result.data)
            client?.urlProtocolDidFinishLoading(self)
        } catch {
            client?.urlProtocol(self, didFailWithError: error)
        }
    }

    override func stopLoading() {}
}

private func encoded<T: Encodable>(_ value: T) throws -> Data {
    try MunicodeJSON.makeEncoder().encode(value)
}

private func makeClient(host: String) throws -> (MunicodeAPIClient, URL) {
    let configuration = URLSessionConfiguration.ephemeral
    configuration.protocolClasses = [StubURLProtocol.self]
    let baseURL = try #require(URL(string: "https://\(host)/control-plane"))
    return (MunicodeAPIClient(session: URLSession(configuration: configuration)), baseURL)
}

private func query(_ request: URLRequest) -> [String: String] {
    let items = request.url.flatMap { URLComponents(url: $0, resolvingAgainstBaseURL: false)?.queryItems } ?? []
    return Dictionary(uniqueKeysWithValues: items.compactMap { item in
        item.value.map { (item.name, $0) }
    })
}

private func captureApiError(_ operation: () async throws -> Void) async -> MunicodeApiError? {
    do {
        try await operation()
        return nil
    } catch let error as MunicodeApiError {
        return error
    } catch {
        return nil
    }
}

@Suite("Municode API client", .serialized)
struct MunicodeAPIClientTests {
    @Test func sendsEveryEndpointWithExpectedMethodPathQueryHeadersAndBody() async throws {
        let host = "routes.network.test"
        let (client, baseURL) = try makeClient(host: host)
        defer { StubURLProtocol.unregister(host: host) }

        let context = APIContext(apiBaseURL: baseURL, token: "secret-token", organizationId: "org / demo")
        let workspace = MockFixtures.readyWorkspace
        let runtimeData = try encoded(MockFixtures.runtimeConfig)
        let healthData = try encoded(HealthStatus(status: "ready"))
        let capabilitiesData = try encoded(MockFixtures.capabilities)
        let loginData = try encoded(MockFixtures.cliLoginSession())
        let meData = try encoded(MockFixtures.me)
        let workspaceData = try encoded(workspace)
        let workspaceListData = try encoded([workspace])
        let selectionsData = try encoded(MockFixtures.selections)
        let historyData = try encoded(MockFixtures.resourceHistory())
        let launchData = try encoded(MockFixtures.launchResponse())
        let recorded = LockedValue<[URLRequest]>([])

        StubURLProtocol.register(host: host) { request in
            recorded.mutate { $0.append(withStreamedBody(request)) }
            let method = request.httpMethod ?? ""
            let path = request.url?.path ?? ""
            switch (method, path) {
            case ("GET", "/control-plane/runtime-config.json"):
                return StubResponse(status: 200, data: runtimeData)
            case ("GET", "/control-plane/health/ready"):
                return StubResponse(status: 200, data: healthData)
            case ("GET", "/control-plane/api/account/capabilities"):
                return StubResponse(status: 200, data: capabilitiesData)
            case ("POST", "/control-plane/api/cli-login-sessions"):
                return StubResponse(status: 201, data: loginData)
            case ("GET", "/control-plane/api/me"):
                return StubResponse(status: 200, data: meData)
            case ("GET", "/control-plane/api/development-workspaces"):
                return StubResponse(status: 200, data: workspaceListData)
            case ("GET", "/control-plane/api/development-workspaces/selections"):
                return StubResponse(status: 200, data: selectionsData)
            case ("GET", let value) where value.hasSuffix("/resource-history"):
                return StubResponse(status: 200, data: historyData)
            case ("POST", let value) where value.hasSuffix("/launch"):
                return StubResponse(status: 200, data: launchData)
            case ("POST", "/control-plane/api/development-workspaces"):
                return StubResponse(status: 201, data: workspaceData)
            case ("DELETE", _):
                return StubResponse(status: 202, data: workspaceData)
            default:
                return StubResponse(status: 200, data: workspaceData)
            }
        }

        _ = try await client.fetchRuntimeConfig(consoleBaseURL: baseURL)
        _ = try await client.checkHealth(apiBaseURL: baseURL)
        _ = try await client.fetchCapabilities(apiBaseURL: baseURL)
        _ = try await client.createCliLoginSession(apiBaseURL: baseURL)
        _ = try await client.fetchMe(apiBaseURL: baseURL, token: context.token)
        _ = try await client.listWorkspaces(context)
        _ = try await client.getWorkspace(context, id: "ws / one")
        _ = try await client.getSelections(context, workspaceId: "ws / one")

        let create = CreateDevelopmentWorkspaceRequest(
            organizationId: context.organizationId, name: "api", imageId: "img", profile: "standard",
            planId: "plan", volumeSizeGb: 20, idempotencyKey: "create-key")
        _ = try await client.createWorkspace(context, request: create)
        for action in WorkspaceAction.allCases {
            _ = try await client.performWorkspaceAction(context, id: "ws / one", action: action)
        }

        let idle = UpdateIdleTimeoutRequest(idleTimeoutMinutes: nil, keepRunning: true)
        _ = try await client.updateIdleTimeout(context, id: "ws / one", request: idle)
        _ = try await client.deleteWorkspace(context, id: "ws / one")

        let ephemeral = LaunchEphemeralVmRequest(
            imageId: "img", profile: "standard", planId: "plan",
            repository: "https://github.com/example/repo.git", baseRef: "main",
            baseCommit: String(repeating: "a", count: 40), pushAuthorized: true,
            acknowledgeIgnoredDataLoss: true, idempotencyKey: "ephemeral-key")
        _ = try await client.launchEphemeralVm(context, workspaceId: "ws / one", request: ephemeral)
        for action in VmAction.allCases {
            _ = try await client.performVmAction(
                context, workspaceId: "ws / one", vmId: "vm / one", action: action, generation: 7)
        }

        let resize = ResizeVmRequest(generation: 7, imageId: "img2", profile: "large", planId: "plan2")
        _ = try await client.resizeVm(
            context, workspaceId: "ws / one", vmId: "vm / one", request: resize)
        let discard = DiscardVmRequest(generation: 7)
        _ = try await client.discardVm(
            context, workspaceId: "ws / one", vmId: "vm / one", request: discard)
        _ = try await client.resourceHistory(context, workspaceId: "ws / one", vmId: "vm / one")
        let gateway = GatewayLaunchRequest(generation: 7, service: .t3)
        _ = try await client.launchGateway(
            context, workspaceId: "ws / one", vmId: "vm / one", request: gateway)

        let requests = recorded.get()
        let expected: [(String, String)] = [
            ("GET", "/control-plane/runtime-config.json"),
            ("GET", "/control-plane/health/ready"),
            ("GET", "/control-plane/api/account/capabilities"),
            ("POST", "/control-plane/api/cli-login-sessions"),
            ("GET", "/control-plane/api/me"),
            ("GET", "/control-plane/api/development-workspaces"),
            ("GET", "/control-plane/api/development-workspaces/ws%20%2F%20one"),
            ("GET", "/control-plane/api/development-workspaces/selections"),
            ("POST", "/control-plane/api/development-workspaces"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/start"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/stop"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/stop-all"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/cancel-idle-stop"),
            ("PUT", "/control-plane/api/development-workspaces/ws%20%2F%20one/idle-timeout"),
            ("DELETE", "/control-plane/api/development-workspaces/ws%20%2F%20one"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/ephemeral"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/start"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/stop"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/cancel-idle-stop"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/resize"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/discard"),
            ("GET", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/resource-history"),
            ("POST", "/control-plane/api/development-workspaces/ws%20%2F%20one/vms/vm%20%2F%20one/launch"),
        ]
        #expect(requests.count == expected.count)
        for (request, expectedRequest) in zip(requests, expected) {
            #expect(request.httpMethod == expectedRequest.0)
            #expect(request.url.flatMap {
                URLComponents(url: $0, resolvingAgainstBaseURL: false)?.percentEncodedPath
            } == expectedRequest.1)
            #expect(request.value(forHTTPHeaderField: "Accept") == "application/json")
        }

        for request in requests.prefix(4) {
            #expect(request.value(forHTTPHeaderField: "Authorization") == nil)
        }
        for request in requests.dropFirst(4) {
            #expect(request.value(forHTTPHeaderField: "Authorization") == "Bearer secret-token")
        }

        for request in requests.prefix(5) {
            #expect(query(request).isEmpty)
        }
        let organizationQuery = ["organizationId": context.organizationId]
        for index in 5..<requests.count where index != 8 {
            var expectedQuery = organizationQuery
            if index == 7 { expectedQuery["workspaceId"] = "ws / one" }
            if index == 14 { expectedQuery["confirmPermanentDeletion"] = "true" }
            #expect(query(requests[index]) == expectedQuery)
        }
        #expect(query(requests[8]).isEmpty)

        let expectedBodies: [Int: Data] = [
            8: try encoded(create),
            13: try encoded(idle),
            15: try encoded(ephemeral),
            16: try encoded(VmGenerationRequest(generation: 7)),
            17: try encoded(VmGenerationRequest(generation: 7)),
            18: try encoded(VmGenerationRequest(generation: 7)),
            19: try encoded(resize),
            20: try encoded(discard),
            22: try encoded(gateway),
        ]
        for (index, request) in requests.enumerated() {
            if let body = expectedBodies[index] {
                #expect(request.httpBody == body)
                #expect(request.value(forHTTPHeaderField: "Content-Type") == "application/json")
            } else {
                #expect(request.httpBody == nil)
                #expect(request.value(forHTTPHeaderField: "Content-Type") == nil)
            }
        }
    }

    @Test func exchangesPendingThenApproved() async throws {
        let host = "exchange.network.test"
        let (client, baseURL) = try makeClient(host: host)
        defer { StubURLProtocol.unregister(host: host) }

        let calls = LockedValue(0)
        let pending = CliLoginSessionStatus(
            sessionId: "cli / one", status: "pending", scopes: ApiKeyScope.cliLoginDefault,
            expiresAt: MockFixtures.referenceDate.addingTimeInterval(600))
        StubURLProtocol.register(host: host) { request in
            #expect(request.httpMethod == "POST")
            #expect(request.url.flatMap {
                URLComponents(url: $0, resolvingAgainstBaseURL: false)?.percentEncodedPath
            } ==
                "/control-plane/api/cli-login-sessions/cli%20%2F%20one/exchange")
            #expect(query(request).isEmpty)
            #expect(request.httpBody == nil)
            #expect(request.value(forHTTPHeaderField: "Accept") == "application/json")
            #expect(request.value(forHTTPHeaderField: "Authorization") == nil)
            let call = calls.mutate { value -> Int in
                defer { value += 1 }
                return value
            }
            return call == 0
                ? StubResponse(status: 202, data: try encoded(pending))
                : StubResponse(status: 200, data: try encoded(MockFixtures.cliExchange))
        }

        #expect(try await client.exchangeCliLoginSession(apiBaseURL: baseURL, sessionId: "cli / one")
            == .pending(pending))
        #expect(try await client.exchangeCliLoginSession(apiBaseURL: baseURL, sessionId: "cli / one")
            == .approved(MockFixtures.cliExchange))
    }

    @Test func mapsStructuredGatewayMaintenanceEmptyAndDecodingErrors() async throws {
        let cases: [(String, Int, [String: String], Data, MunicodeApiError)] = [
            (
                "conflict.network.test", 409, [:],
                Data(#"{"error":{"code":"workspace_generation_conflict","message":"The VM changed.","details":[]}}"#.utf8),
                .http(
                    status: 409,
                    body: ErrorBody(code: "workspace_generation_conflict", message: "The VM changed."),
                    retryAfterSeconds: nil)
            ),
            (
                "forbidden.network.test", 403, [:],
                Data(#"{"error":{"code":"forbidden","message":"Forbidden.","details":[]}}"#.utf8),
                .http(
                    status: 403, body: ErrorBody(code: "forbidden", message: "Forbidden."),
                    retryAfterSeconds: nil)
            ),
            (
                "maintenance.network.test", 503, ["Retry-After": "30"],
                Data(#"{"error":{"code":"workspace_maintenance","message":"Maintenance.","details":[]}}"#.utf8),
                .http(
                    status: 503, body: ErrorBody(code: "workspace_maintenance", message: "Maintenance."),
                    retryAfterSeconds: 30)
            ),
            (
                "empty.network.test", 503, [:], Data(),
                .http(status: 503, body: nil, retryAfterSeconds: nil)
            ),
            (
                "non-json.network.test", 503, [:], Data("Service unavailable".utf8),
                .http(status: 503, body: nil, retryAfterSeconds: nil)
            ),
        ]

        for (host, status, headers, data, expected) in cases {
            let (client, baseURL) = try makeClient(host: host)
            StubURLProtocol.register(host: host) { _ in
                StubResponse(status: status, headers: headers, data: data)
            }
            let context = APIContext(apiBaseURL: baseURL, token: "token", organizationId: "org")
            let error = await captureApiError { _ = try await client.listWorkspaces(context) }
            #expect(error == expected)
            StubURLProtocol.unregister(host: host)
        }

        let gatewayHost = "gateway-error.network.test"
        let (gatewayClient, gatewayBaseURL) = try makeClient(host: gatewayHost)
        defer { StubURLProtocol.unregister(host: gatewayHost) }
        StubURLProtocol.register(host: gatewayHost) { _ in
            StubResponse(
                status: 409,
                data: Data(#"{"error":"workspace_gateway_not_ready_or_authorized"}"#.utf8))
        }
        let gatewayContext = APIContext(apiBaseURL: gatewayBaseURL, token: "token", organizationId: "org")
        let gatewayError = await captureApiError {
            _ = try await gatewayClient.launchGateway(
                gatewayContext, workspaceId: "ws", vmId: "vm",
                request: GatewayLaunchRequest(generation: 1, service: .t3))
        }
        #expect(gatewayError == .http(
            status: 409,
            body: ErrorBody(code: "workspace_gateway_not_ready_or_authorized", message: ""),
            retryAfterSeconds: nil))

        let decodingHost = "decoding.network.test"
        let (decodingClient, decodingBaseURL) = try makeClient(host: decodingHost)
        defer { StubURLProtocol.unregister(host: decodingHost) }
        StubURLProtocol.register(host: decodingHost) { _ in
            StubResponse(status: 200, data: Data(#"{"not":"a workspace list"}"#.utf8))
        }
        let decodingContext = APIContext(apiBaseURL: decodingBaseURL, token: "token", organizationId: "org")
        let decodingError = await captureApiError {
            _ = try await decodingClient.listWorkspaces(decodingContext)
        }
        #expect(decodingError == .decoding("The response body could not be decoded."))
    }

    @Test func acceptsBothPermanentDeletionSuccessStatuses() async throws {
        let host = "delete-status.network.test"
        let (client, baseURL) = try makeClient(host: host)
        defer { StubURLProtocol.unregister(host: host) }

        let calls = LockedValue(0)
        let workspaceData = try encoded(MockFixtures.readyWorkspace)
        StubURLProtocol.register(host: host) { _ in
            let call = calls.mutate { value -> Int in
                defer { value += 1 }
                return value
            }
            return StubResponse(status: call == 0 ? 202 : 200, data: workspaceData)
        }
        let context = APIContext(apiBaseURL: baseURL, token: "token", organizationId: "org")

        #expect(try await client.deleteWorkspace(context, id: "ws").id == MockFixtures.readyWorkspace.id)
        #expect(try await client.deleteWorkspace(context, id: "ws").id == MockFixtures.readyWorkspace.id)
    }

    @Test func mapsTransportErrorsWithoutLeakingRequestSecrets() async throws {
        let host = "transport.network.test"
        let (client, baseURL) = try makeClient(host: host)
        defer { StubURLProtocol.unregister(host: host) }
        StubURLProtocol.register(host: host) { _ in throw URLError(.timedOut) }

        let context = APIContext(
            apiBaseURL: baseURL, token: "bearer-secret", organizationId: "org")
        let error = await captureApiError {
            _ = try await client.launchGateway(
                context, workspaceId: "ws", vmId: "vm",
                request: GatewayLaunchRequest(generation: 1, service: .t3))
        }
        #expect(error == .transport(
            code: URLError.timedOut.rawValue, message: "A network error prevented the request."))
        #expect(!String(describing: error).contains("bearer-secret"))
    }

    @Test func launchFlowRejectsNonHttpsUserinfoAndExpiredURLsWithoutExposingCode() throws {
        let now = MockFixtures.referenceDate
        let cases: [(GatewayLaunchResponse, LaunchURLRejection)] = [
            (
                GatewayLaunchResponse(
                    url: "http://t3.example.com/launch?code=secret-code",
                    expiresAt: now.addingTimeInterval(60)),
                .notHTTPS
            ),
            (
                GatewayLaunchResponse(
                    url: "https://user:password@t3.example.com/launch?code=secret-code",
                    expiresAt: now.addingTimeInterval(60)),
                .embeddedCredentials
            ),
            (
                GatewayLaunchResponse(
                    url: "https://t3.example.com/launch?code=secret-code",
                    expiresAt: now.addingTimeInterval(-1)),
                .expired
            ),
        ]

        for (response, rejection) in cases {
            do {
                _ = try LaunchURLValidator.validate(response, now: now)
                Issue.record("Expected launch URL rejection")
            } catch let error as MunicodeApiError {
                #expect(error == .invalidLaunchURL(rejection))
                #expect(!String(describing: error).contains("secret-code"))
            }
        }
    }
}

/// `URLSession` moves `httpBody` into `httpBodyStream` before a `URLProtocol` sees it.
private func withStreamedBody(_ request: URLRequest) -> URLRequest {
    guard request.httpBody == nil, let stream = request.httpBodyStream else { return request }
    var data = Data()
    var buffer = [UInt8](repeating: 0, count: 4096)
    stream.open()
    defer { stream.close() }
    while stream.hasBytesAvailable {
        let count = stream.read(&buffer, maxLength: buffer.count)
        if count <= 0 { break }
        data.append(buffer, count: count)
    }
    var copy = request
    copy.httpBodyStream = nil
    copy.httpBody = data
    return copy
}
