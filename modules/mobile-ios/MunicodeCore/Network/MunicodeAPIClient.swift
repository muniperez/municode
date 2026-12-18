// SPDX-License-Identifier: MPL-2.0

import Foundation

public actor MunicodeAPIClient: MunicodeAPIClientProtocol {
    private let session: URLSession

    public init(session: URLSession = .shared) {
        self.session = session
    }

    // MARK: - Discovery & health

    public func fetchRuntimeConfig(consoleBaseURL: URL) async throws -> RuntimeConfig {
        try await send(
            baseURL: consoleBaseURL, path: ["runtime-config.json"], method: "GET",
            expectedStatuses: [200], response: RuntimeConfig.self)
    }

    public func checkHealth(apiBaseURL: URL) async throws -> HealthStatus {
        try await send(
            baseURL: apiBaseURL, path: ["health", "ready"], method: "GET",
            expectedStatuses: [200], response: HealthStatus.self)
    }

    public func fetchCapabilities(apiBaseURL: URL) async throws -> AccountCapabilities {
        try await send(
            baseURL: apiBaseURL, path: ["api", "account", "capabilities"], method: "GET",
            expectedStatuses: [200], response: AccountCapabilities.self)
    }

    // MARK: - Authentication

    public func createCliLoginSession(apiBaseURL: URL) async throws -> CliLoginSessionCreateResponse {
        try await send(
            baseURL: apiBaseURL, path: ["api", "cli-login-sessions"], method: "POST",
            expectedStatuses: [201], response: CliLoginSessionCreateResponse.self)
    }

    public func exchangeCliLoginSession(apiBaseURL: URL, sessionId: String) async throws
        -> CliLoginExchangeResult {
        let result = try await execute(
            baseURL: apiBaseURL, path: ["api", "cli-login-sessions", sessionId, "exchange"],
            method: "POST", expectedStatuses: [200, 202])
        if result.response.statusCode == 202 {
            guard !result.data.isEmpty else { return .pending(nil) }
            return .pending(try decode(CliLoginSessionStatus.self, from: result.data))
        }
        return .approved(try decode(CliLoginSessionExchangeResponse.self, from: result.data))
    }

    public func fetchMe(apiBaseURL: URL, token: String) async throws -> MeResponse {
        try await send(
            baseURL: apiBaseURL, path: ["api", "me"], method: "GET", token: token,
            expectedStatuses: [200], response: MeResponse.self)
    }

    // MARK: - Workspaces

    public func listWorkspaces(_ context: APIContext) async throws -> [DevelopmentWorkspace] {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces"], method: "GET",
            response: [DevelopmentWorkspace].self)
    }

    public func getWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", id], method: "GET",
            response: DevelopmentWorkspace.self)
    }

    public func getSelections(_ context: APIContext, workspaceId: String?) async throws -> WorkspaceSelections {
        var queryItems = organizationQuery(context)
        if let workspaceId {
            queryItems.append(URLQueryItem(name: "workspaceId", value: workspaceId))
        }
        return try await send(
            baseURL: context.apiBaseURL, path: ["api", "development-workspaces", "selections"],
            queryItems: queryItems, method: "GET", token: context.token,
            expectedStatuses: [200], response: WorkspaceSelections.self)
    }

    public func createWorkspace(_ context: APIContext, request: CreateDevelopmentWorkspaceRequest) async throws
        -> DevelopmentWorkspace {
        try await send(
            baseURL: context.apiBaseURL, path: ["api", "development-workspaces"], method: "POST",
            token: context.token, body: request, expectedStatuses: [201],
            response: DevelopmentWorkspace.self)
    }

    public func performWorkspaceAction(_ context: APIContext, id: String, action: WorkspaceAction) async throws
        -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", id, action.rawValue], method: "POST",
            response: DevelopmentWorkspace.self)
    }

    public func updateIdleTimeout(
        _ context: APIContext, id: String, request: UpdateIdleTimeoutRequest
    ) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", id, "idle-timeout"], method: "PUT",
            body: request, response: DevelopmentWorkspace.self)
    }

    public func deleteWorkspace(_ context: APIContext, id: String) async throws -> DevelopmentWorkspace {
        try await send(
            baseURL: context.apiBaseURL, path: ["api", "development-workspaces", id],
            queryItems: organizationQuery(context) + [
                URLQueryItem(name: "confirmPermanentDeletion", value: "true")
            ],
            method: "DELETE", token: context.token, expectedStatuses: [200, 202],
            response: DevelopmentWorkspace.self)
    }

    // MARK: - VMs

    public func launchEphemeralVm(
        _ context: APIContext, workspaceId: String, request: LaunchEphemeralVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", workspaceId, "vms", "ephemeral"],
            method: "POST", body: request, response: DevelopmentWorkspace.self)
    }

    public func performVmAction(
        _ context: APIContext, workspaceId: String, vmId: String, action: VmAction, generation: Int64
    ) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context,
            path: ["api", "development-workspaces", workspaceId, "vms", vmId, action.rawValue],
            method: "POST", body: VmGenerationRequest(generation: generation),
            response: DevelopmentWorkspace.self)
    }

    public func resizeVm(
        _ context: APIContext, workspaceId: String, vmId: String, request: ResizeVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", workspaceId, "vms", vmId, "resize"],
            method: "POST", body: request, response: DevelopmentWorkspace.self)
    }

    public func discardVm(
        _ context: APIContext, workspaceId: String, vmId: String, request: DiscardVmRequest
    ) async throws -> DevelopmentWorkspace {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", workspaceId, "vms", vmId, "discard"],
            method: "POST", body: request, response: DevelopmentWorkspace.self)
    }

    public func resourceHistory(_ context: APIContext, workspaceId: String, vmId: String) async throws
        -> DevelopmentWorkspaceVmResourceHistory {
        try await workspaceRequest(
            context,
            path: ["api", "development-workspaces", workspaceId, "vms", vmId, "resource-history"],
            method: "GET", response: DevelopmentWorkspaceVmResourceHistory.self)
    }

    public func launchGateway(
        _ context: APIContext, workspaceId: String, vmId: String, request: GatewayLaunchRequest
    ) async throws -> GatewayLaunchResponse {
        try await workspaceRequest(
            context, path: ["api", "development-workspaces", workspaceId, "vms", vmId, "launch"],
            method: "POST", body: request, response: GatewayLaunchResponse.self)
    }

    // MARK: - Request execution

    private func workspaceRequest<Response: Decodable>(
        _ context: APIContext,
        path: [String],
        method: String,
        response: Response.Type
    ) async throws -> Response {
        try await send(
            baseURL: context.apiBaseURL, path: path, queryItems: organizationQuery(context),
            method: method, token: context.token, expectedStatuses: [200], response: response)
    }

    private func workspaceRequest<Body: Encodable, Response: Decodable>(
        _ context: APIContext,
        path: [String],
        method: String,
        body: Body,
        response: Response.Type
    ) async throws -> Response {
        try await send(
            baseURL: context.apiBaseURL, path: path, queryItems: organizationQuery(context),
            method: method, token: context.token, body: body, expectedStatuses: [200],
            response: response)
    }

    private func send<Response: Decodable>(
        baseURL: URL,
        path: [String],
        queryItems: [URLQueryItem] = [],
        method: String,
        token: String? = nil,
        expectedStatuses: Set<Int>,
        response: Response.Type
    ) async throws -> Response {
        let result = try await execute(
            baseURL: baseURL, path: path, queryItems: queryItems, method: method,
            token: token, expectedStatuses: expectedStatuses)
        return try decode(response, from: result.data)
    }

    private func send<Body: Encodable, Response: Decodable>(
        baseURL: URL,
        path: [String],
        queryItems: [URLQueryItem] = [],
        method: String,
        token: String? = nil,
        body: Body,
        expectedStatuses: Set<Int>,
        response: Response.Type
    ) async throws -> Response {
        let bodyData: Data
        do {
            bodyData = try MunicodeJSON.makeEncoder().encode(body)
        } catch {
            throw MunicodeApiError.decoding("The request body could not be encoded.")
        }
        let result = try await execute(
            baseURL: baseURL, path: path, queryItems: queryItems, method: method,
            token: token, body: bodyData, expectedStatuses: expectedStatuses)
        return try decode(response, from: result.data)
    }

    private func execute(
        baseURL: URL,
        path: [String],
        queryItems: [URLQueryItem] = [],
        method: String,
        token: String? = nil,
        body: Data? = nil,
        expectedStatuses: Set<Int>
    ) async throws -> (data: Data, response: HTTPURLResponse) {
        var request = URLRequest(url: try makeURL(baseURL: baseURL, path: path, queryItems: queryItems))
        request.httpMethod = method
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        if let token {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        if let body {
            request.httpBody = body
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }

        let data: Data
        let response: URLResponse
        do {
            (data, response) = try await session.data(for: request)
        } catch let error as URLError {
            throw MunicodeApiError.transport(
                code: error.errorCode, message: "A network error prevented the request.")
        } catch {
            throw MunicodeApiError.transport(
                code: -1, message: "A network error prevented the request.")
        }

        guard let httpResponse = response as? HTTPURLResponse else {
            throw MunicodeApiError.transport(
                code: -1, message: "The server returned an invalid network response.")
        }
        guard expectedStatuses.contains(httpResponse.statusCode) else {
            throw MunicodeApiError.http(
                status: httpResponse.statusCode,
                body: errorBody(from: data),
                retryAfterSeconds: retryAfterSeconds(from: httpResponse))
        }
        return (data, httpResponse)
    }

    private func decode<Value: Decodable>(_ type: Value.Type, from data: Data) throws -> Value {
        do {
            return try MunicodeJSON.makeDecoder().decode(type, from: data)
        } catch {
            throw MunicodeApiError.decoding("The response body could not be decoded.")
        }
    }

    private func errorBody(from data: Data) -> ErrorBody? {
        guard !data.isEmpty else { return nil }
        if let response = try? MunicodeJSON.makeDecoder().decode(ErrorResponse.self, from: data) {
            return response.error
        }
        if let response = try? MunicodeJSON.makeDecoder().decode(GatewayErrorResponse.self, from: data) {
            return ErrorBody(code: response.error, message: "")
        }
        return nil
    }

    private func retryAfterSeconds(from response: HTTPURLResponse) -> Int? {
        guard let value = response.value(forHTTPHeaderField: "Retry-After"),
              let seconds = Int(value.trimmingCharacters(in: .whitespacesAndNewlines)),
              seconds >= 0 else { return nil }
        return seconds
    }

    private func organizationQuery(_ context: APIContext) -> [URLQueryItem] {
        [URLQueryItem(name: "organizationId", value: context.organizationId)]
    }

    private func makeURL(baseURL: URL, path: [String], queryItems: [URLQueryItem]) throws -> URL {
        guard var components = URLComponents(url: baseURL, resolvingAgainstBaseURL: false) else {
            throw MunicodeApiError.invalidInput("The instance URL is invalid.")
        }
        let encodedSegments = try path.map(percentEncodedPathSegment)
        var combinedPath = components.percentEncodedPath
        if combinedPath.isEmpty {
            combinedPath = "/"
        } else if !combinedPath.hasSuffix("/") {
            combinedPath += "/"
        }
        components.percentEncodedPath = combinedPath + encodedSegments.joined(separator: "/")
        components.queryItems = queryItems.isEmpty ? nil : queryItems
        components.fragment = nil
        guard let url = components.url else {
            throw MunicodeApiError.invalidInput("The request URL is invalid.")
        }
        return url
    }

    private func percentEncodedPathSegment(_ segment: String) throws -> String {
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~"))
        guard let encoded = segment.addingPercentEncoding(withAllowedCharacters: allowed) else {
            throw MunicodeApiError.invalidInput("A request identifier is invalid.")
        }
        return encoded
    }
}

private struct GatewayErrorResponse: Decodable {
    let error: String
}
