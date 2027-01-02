package dev.opendevhub.app.data

import kotlinx.coroutines.test.runTest
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

class OpenDevHubApiTest {
    private lateinit var server: MockWebServer
    private lateinit var api: OpenDevHubApi

    @Before
    fun setUp() {
        server = MockWebServer()
        server.start()
        api = OpenDevHubApi()
    }

    @After
    fun tearDown() {
        server.shutdown()
    }

    @Test
    fun normalizeBaseUrl_addsHttpSchemeAndTrimsTrailingSlash() {
        assertEquals("http://192.168.1.10:8080", OpenDevHubApi.normalizeBaseUrl("192.168.1.10:8080/"))
        assertEquals("https://hub.local", OpenDevHubApi.normalizeBaseUrl("https://hub.local///"))
    }

    @Test
    fun loginAndBootstrap_parsesResponseAndPersistsCookie() = runTest {
        server.enqueue(
            MockResponse()
                .setResponseCode(200)
                .addHeader("Set-Cookie", "odh_auth=abc123; Path=/; HttpOnly")
                .setBody("""{"ok":true,"hostName":"proxmox-dev"}"""),
        )
        server.enqueue(
            MockResponse()
                .setResponseCode(200)
                .setBody(
                    """
                    {
                      "hostName": "proxmox-dev",
                      "workspaces": [
                        {
                          "id": "acme/open-dev-hub",
                          "owner": "acme",
                          "name": "open-dev-hub",
                          "localPath": "/home/dev/workspaces/acme/open-dev-hub",
                          "provider": "GitHub",
                          "currentBranch": "main",
                          "changedFilesCount": 2
                        }
                      ],
                      "sessions": [],
                      "agents": [
                        {
                          "id": "1",
                          "handle": "agy",
                          "name": "Antigravity",
                          "driverKind": "CliWrapper",
                          "modelOrCommand": "agy",
                          "approvalPolicy": "AskOnWriteAndShell",
                          "isCoordinator": true,
                          "defaultReasoning": "Medium",
                          "defaultModel": "gemini-4-neon-medium",
                          "models": ["gemini-4-neon-medium", "gemini-4-neon-high"],
                          "reasoningLevels": ["Low", "Medium", "High"]
                        }
                      ],
                      "usage": []
                    }
                    """.trimIndent(),
                ),
        )

        val baseUrl = server.url("/").toString()
        val login = api.login(baseUrl, "secret")
        assertTrue(login.ok)
        assertEquals("proxmox-dev", login.hostName)

        val boot = api.bootstrap()
        assertEquals("proxmox-dev", boot.hostName)
        assertEquals(1, boot.workspaces.size)
        assertEquals("open-dev-hub", boot.workspaces.first().name)
        assertEquals(1, boot.agents.size)
        assertEquals("agy", boot.agents.first().handle)

        // Verify the cookie was sent on the second request
        server.takeRequest()
        val bootstrapReq = server.takeRequest()
        assertTrue(bootstrapReq.getHeader("Cookie").orEmpty().contains("odh_auth=abc123"))
    }
}
