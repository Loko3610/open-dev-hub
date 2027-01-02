package dev.opendevhub.app.data

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.withContext
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import okhttp3.Cookie
import okhttp3.CookieJar
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.MultipartBody
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.sse.EventSource
import okhttp3.sse.EventSourceListener
import okhttp3.sse.EventSources
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit

class UnauthorizedException : IOException("Session expired or unauthorized")

class ApiException(val code: Int, override val message: String) : IOException(message)

class SimpleCookieJar(
    private val onCookieChanged: ((String) -> Unit)? = null,
) : CookieJar {
    private val store = ConcurrentHashMap<String, MutableList<Cookie>>()

    fun seedFromHeader(url: String, rawCookieHeader: String) {
        val httpUrl = url.toHttpUrlOrNull() ?: return
        if (rawCookieHeader.isBlank()) return
        val cookies = rawCookieHeader.split(";").mapNotNull { part ->
            val trimmed = part.trim()
            val eq = trimmed.indexOf('=')
            if (eq <= 0) return@mapNotNull null
            Cookie.Builder()
                .name(trimmed.substring(0, eq).trim())
                .value(trimmed.substring(eq + 1).trim())
                .domain(httpUrl.host)
                .path("/")
                .build()
        }.toMutableList()
        if (cookies.isNotEmpty()) {
            store[httpUrl.host] = cookies
        }
    }

    fun exportHeader(url: String): String {
        val host = url.toHttpUrlOrNull()?.host ?: return ""
        val list = store[host] ?: return ""
        return list.joinToString("; ") { "${it.name}=${it.value}" }
    }

    fun clear() {
        store.clear()
        onCookieChanged?.invoke("")
    }

    override fun saveFromResponse(url: HttpUrl, cookies: List<Cookie>) {
        if (cookies.isEmpty()) return
        val existing = store.getOrPut(url.host) { mutableListOf() }
        synchronized(existing) {
            for (cookie in cookies) {
                existing.removeAll { it.name == cookie.name }
                if (cookie.expiresAt > System.currentTimeMillis() && cookie.value.isNotEmpty()) {
                    existing.add(cookie)
                }
            }
            onCookieChanged?.invoke(existing.joinToString("; ") { "${it.name}=${it.value}" })
        }
    }

    override fun loadForRequest(url: HttpUrl): List<Cookie> {
        val existing = store[url.host] ?: return emptyList()
        val now = System.currentTimeMillis()
        synchronized(existing) {
            existing.removeAll { it.expiresAt <= now }
            return existing.toList()
        }
    }
}

class OpenDevHubApi(
    private val cookieJar: SimpleCookieJar = SimpleCookieJar(),
) {
    val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
        coerceInputValues = true
    }

    private val jsonMediaType = "application/json; charset=utf-8".toMediaType()

    private val client: OkHttpClient = OkHttpClient.Builder()
        .cookieJar(cookieJar)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .writeTimeout(30, TimeUnit.SECONDS)
        .build()

    private val sseClient: OkHttpClient = client.newBuilder()
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    @Volatile
    var baseUrl: String = ""
        private set

    fun configure(url: String, savedCookie: String = "") {
        baseUrl = normalizeBaseUrl(url)
        if (savedCookie.isNotBlank() && baseUrl.isNotBlank()) {
            cookieJar.seedFromHeader(baseUrl, savedCookie)
        }
    }

    fun currentCookieHeader(): String =
        if (baseUrl.isBlank()) "" else cookieJar.exportHeader(baseUrl)

    fun clearSession() {
        cookieJar.clear()
    }

    suspend fun checkHealth(url: String = baseUrl): MobileHealthResponse = withContext(Dispatchers.IO) {
        val target = normalizeBaseUrl(url)
        val req = Request.Builder()
            .url("$target/api/mobile/health")
            .get()
            .build()
        executeJson(req)
    }

    suspend fun login(url: String, password: String, rememberMe: Boolean = true): MobileLoginResponse =
        withContext(Dispatchers.IO) {
            val target = normalizeBaseUrl(url)
            baseUrl = target
            val body = json.encodeToString(MobileLoginRequest(password, rememberMe))
                .toRequestBody(jsonMediaType)
            val req = Request.Builder()
                .url("$target/api/mobile/auth/login")
                .post(body)
                .build()
            client.newCall(req).execute().use { resp ->
                val text = resp.body?.string().orEmpty()
                if (resp.code == 401) {
                    throw ApiException(401, "Invalid master password")
                }
                if (!resp.isSuccessful) {
                    throw ApiException(resp.code, parseErrorMessage(text, "Login failed (${resp.code})"))
                }
                json.decodeFromString<MobileLoginResponse>(text)
            }
        }

    suspend fun logout() = withContext(Dispatchers.IO) {
        if (baseUrl.isBlank()) return@withContext
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/auth/logout")
            .post("{}".toRequestBody(jsonMediaType))
            .build()
        runCatching { client.newCall(req).execute().close() }
        cookieJar.clear()
    }

    suspend fun bootstrap(): MobileBootstrapResponse = withContext(Dispatchers.IO) {
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/bootstrap")
            .get()
            .build()
        executeJson(req)
    }

    suspend fun createSession(workspaceId: String, title: String? = null): MobileSessionDto =
        withContext(Dispatchers.IO) {
            val body = json.encodeToString(MobileCreateSessionRequest(workspaceId, title))
                .toRequestBody(jsonMediaType)
            val req = Request.Builder()
                .url("$baseUrl/api/mobile/sessions")
                .post(body)
                .build()
            executeJson(req)
        }

    suspend fun renameSession(sessionId: String, title: String) = withContext(Dispatchers.IO) {
        val body = json.encodeToString(MobileRenameSessionRequest(title)).toRequestBody(jsonMediaType)
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/sessions/$sessionId")
            .patch(body)
            .build()
        executeEmpty(req)
    }

    suspend fun deleteSession(sessionId: String) = withContext(Dispatchers.IO) {
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/sessions/$sessionId")
            .delete()
            .build()
        executeEmpty(req)
    }

    suspend fun getSessionDetail(sessionId: String): MobileSessionDetailResponse =
        withContext(Dispatchers.IO) {
            val req = Request.Builder()
                .url("$baseUrl/api/mobile/sessions/$sessionId")
                .get()
                .build()
            executeJson(req)
        }

    suspend fun sendMessage(sessionId: String, request: MobileSendMessageRequest) =
        withContext(Dispatchers.IO) {
            val body = json.encodeToString(request).toRequestBody(jsonMediaType)
            val req = Request.Builder()
                .url("$baseUrl/api/mobile/sessions/$sessionId/messages")
                .post(body)
                .build()
            executeEmpty(req)
        }

    suspend fun cancelTurn(sessionId: String) = withContext(Dispatchers.IO) {
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/sessions/$sessionId/cancel")
            .post("{}".toRequestBody(jsonMediaType))
            .build()
        executeEmpty(req)
    }

    suspend fun resolveApproval(sessionId: String, approved: Boolean) = withContext(Dispatchers.IO) {
        val body = json.encodeToString(MobileApprovalRequest(approved)).toRequestBody(jsonMediaType)
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/sessions/$sessionId/approval")
            .post(body)
            .build()
        executeEmpty(req)
    }

    suspend fun uploadImage(bytes: ByteArray, fileName: String, mimeType: String): UploadedImageDto =
        withContext(Dispatchers.IO) {
            val multipart = MultipartBody.Builder()
                .setType(MultipartBody.FORM)
                .addFormDataPart(
                    "file",
                    fileName,
                    bytes.toRequestBody(mimeType.toMediaType()),
                )
                .build()
            val req = Request.Builder()
                .url("$baseUrl/api/chat/uploads")
                .post(multipart)
                .build()
            executeJson(req)
        }

    suspend fun getGitStatus(workspaceId: String): MobileGitStatusResponse = withContext(Dispatchers.IO) {
        val encoded = java.net.URLEncoder.encode(workspaceId, "UTF-8")
        val req = Request.Builder()
            .url("$baseUrl/api/mobile/git/status?workspaceId=$encoded")
            .get()
            .build()
        executeJson(req)
    }

    suspend fun checkoutBranch(workspaceId: String, branchName: String, createNew: Boolean = false) =
        withContext(Dispatchers.IO) {
            val body = json.encodeToString(MobileGitCheckoutRequest(workspaceId, branchName, createNew))
                .toRequestBody(jsonMediaType)
            val req = Request.Builder()
                .url("$baseUrl/api/mobile/git/checkout")
                .post(body)
                .build()
            executeEmpty(req)
        }

    fun streamSession(sessionId: String): Flow<MobileSessionDetailResponse> = callbackFlow {
        var currentSource: EventSource? = null
        var closed = false

        fun connect() {
            if (closed || !isActive || baseUrl.isBlank()) return
            val request = Request.Builder()
                .url("$baseUrl/api/mobile/sessions/$sessionId/stream")
                .header("Accept", "text/event-stream")
                .build()

            val factory = EventSources.createFactory(sseClient)
            currentSource = factory.newEventSource(
                request,
                object : EventSourceListener() {
                    override fun onEvent(
                        eventSource: EventSource,
                        id: String?,
                        type: String?,
                        data: String,
                    ) {
                        if (type == "snapshot" || type == null) {
                            runCatching {
                                json.decodeFromString<MobileSessionDetailResponse>(data)
                            }.onSuccess { detail ->
                                trySend(detail)
                            }
                        }
                    }

                    override fun onFailure(
                        eventSource: EventSource,
                        t: Throwable?,
                        response: Response?,
                    ) {
                        if (response?.code == 401) {
                            close(UnauthorizedException())
                            return
                        }
                        if (!closed && isActive) {
                            // Reconnect after brief backoff
                            eventSource.cancel()
                        }
                    }
                },
            )
        }

        connect()

        // Periodic reconnect guard if SSE drops silently
        while (!closed && isActive) {
            delay(5000)
        }

        awaitClose {
            closed = true
            currentSource?.cancel()
        }
    }

    private inline fun <reified T> executeJson(request: Request): T {
        client.newCall(request).execute().use { resp ->
            if (resp.code == 401) throw UnauthorizedException()
            val text = resp.body?.string().orEmpty()
            if (!resp.isSuccessful) {
                throw ApiException(resp.code, parseErrorMessage(text, "Request failed (${resp.code})"))
            }
            return json.decodeFromString(text)
        }
    }

    private fun executeEmpty(request: Request) {
        client.newCall(request).execute().use { resp ->
            if (resp.code == 401) throw UnauthorizedException()
            val text = resp.body?.string().orEmpty()
            if (!resp.isSuccessful) {
                throw ApiException(resp.code, parseErrorMessage(text, "Request failed (${resp.code})"))
            }
        }
    }

    private fun parseErrorMessage(body: String, fallback: String): String {
        if (body.isBlank()) return fallback
        return runCatching {
            val regex = """"error"\s*:\s*"([^"]+)"""".toRegex()
            regex.find(body)?.groupValues?.getOrNull(1) ?: fallback
        }.getOrDefault(fallback)
    }

    companion object {
        fun normalizeBaseUrl(raw: String): String {
            var trimmed = raw.trim().trimEnd('/')
            if (trimmed.isBlank()) return ""
            if (!trimmed.startsWith("http://", ignoreCase = true) &&
                !trimmed.startsWith("https://", ignoreCase = true)
            ) {
                trimmed = "http://$trimmed"
            }
            return trimmed
        }
    }
}
