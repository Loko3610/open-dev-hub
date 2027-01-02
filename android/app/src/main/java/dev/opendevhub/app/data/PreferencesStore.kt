package dev.opendevhub.app.data

import android.content.Context
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import dev.opendevhub.app.ui.theme.ThemePreference
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map

private val Context.dataStore by preferencesDataStore(name = "open_dev_hub_prefs")

data class SavedSettings(
    val serverUrl: String = "",
    val hostName: String = "",
    val sessionCookie: String = "",
    val themePreference: ThemePreference = ThemePreference.LIGHT,
    val lastSessionId: String = "",
)

class PreferencesStore(private val context: Context) {
    private object Keys {
        val SERVER_URL = stringPreferencesKey("server_url")
        val HOST_NAME = stringPreferencesKey("host_name")
        val SESSION_COOKIE = stringPreferencesKey("session_cookie")
        val THEME = stringPreferencesKey("theme")
        val LAST_SESSION_ID = stringPreferencesKey("last_session_id")
    }

    val settingsFlow: Flow<SavedSettings> = context.dataStore.data.map { prefs ->
        SavedSettings(
            serverUrl = prefs[Keys.SERVER_URL].orEmpty(),
            hostName = prefs[Keys.HOST_NAME].orEmpty(),
            sessionCookie = prefs[Keys.SESSION_COOKIE].orEmpty(),
            themePreference = prefs[Keys.THEME]?.let {
                runCatching { ThemePreference.valueOf(it) }.getOrNull()
            } ?: ThemePreference.LIGHT,
            lastSessionId = prefs[Keys.LAST_SESSION_ID].orEmpty(),
        )
    }

    suspend fun getSettings(): SavedSettings = settingsFlow.first()

    suspend fun saveConnection(serverUrl: String, hostName: String, sessionCookie: String) {
        context.dataStore.edit { prefs ->
            prefs[Keys.SERVER_URL] = serverUrl
            prefs[Keys.HOST_NAME] = hostName
            prefs[Keys.SESSION_COOKIE] = sessionCookie
        }
    }

    suspend fun saveSessionCookie(cookie: String) {
        context.dataStore.edit { prefs ->
            prefs[Keys.SESSION_COOKIE] = cookie
        }
    }

    suspend fun clearSessionCookie() {
        context.dataStore.edit { prefs ->
            prefs[Keys.SESSION_COOKIE] = ""
        }
    }

    suspend fun saveTheme(theme: ThemePreference) {
        context.dataStore.edit { prefs ->
            prefs[Keys.THEME] = theme.name
        }
    }

    suspend fun saveLastSessionId(sessionId: String) {
        context.dataStore.edit { prefs ->
            prefs[Keys.LAST_SESSION_ID] = sessionId
        }
    }
}
