package dev.opendevhub.app.ui.theme

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

@Immutable
data class HubPalette(
    val canvas: Color,
    val surfaceElevated: Color,
    val surfaceSubtle: Color,
    val glassSurface: Color,
    val glassBorder: Color,
    val userBubble: Color,
    val inlineCodeBg: Color,
    val inlineCodeText: Color,
    val inkPrimary: Color,
    val inkSecondary: Color,
    val inkTertiary: Color,
    val accent: Color,
    val accentSoft: Color,
    val diffAdd: Color,
    val diffRemove: Color,
    val sendButtonActive: Color,
    val sendButtonIdle: Color,
    val sendButtonIconActive: Color,
    val sendButtonIconIdle: Color,
    val selectedRowBg: Color,
    val divider: Color,
    val warningBg: Color,
    val warningInk: Color,
)

val LightHubPalette = HubPalette(
    canvas = Color(0xFFFFFFFF),
    surfaceElevated = Color(0xFFFAFAFC),
    surfaceSubtle = Color(0xFFF3F3F6),
    glassSurface = Color(0xF5FFFFFF),
    glassBorder = Color(0xFFE6E6EC),
    userBubble = Color(0xFFEFEFF2),
    inlineCodeBg = Color(0xFFF2F3F5),
    inlineCodeText = Color(0xFF1D1D20),
    inkPrimary = Color(0xFF111114),
    inkSecondary = Color(0xFF6B6B72),
    inkTertiary = Color(0xFF9898A0),
    accent = Color(0xFF5A65F6),
    accentSoft = Color(0xFFEEEFFF),
    diffAdd = Color(0xFF22A06B),
    diffRemove = Color(0xFFE34935),
    sendButtonActive = Color(0xFF18181B),
    sendButtonIdle = Color(0xFFDCDCE2),
    sendButtonIconActive = Color(0xFFFFFFFF),
    sendButtonIconIdle = Color(0xFFFFFFFF),
    selectedRowBg = Color(0xFFF2F2F5),
    divider = Color(0xFFEAEAEF),
    warningBg = Color(0xFFFFF7E6),
    warningInk = Color(0xFFB45309),
)

val DarkHubPalette = HubPalette(
    canvas = Color(0xFF0E0F12),
    surfaceElevated = Color(0xFF16181D),
    surfaceSubtle = Color(0xFF1E2028),
    glassSurface = Color(0xF21A1C23),
    glassBorder = Color(0xFF2B2E38),
    userBubble = Color(0xFF22252F),
    inlineCodeBg = Color(0xFF232630),
    inlineCodeText = Color(0xFFE4E6EE),
    inkPrimary = Color(0xFFF4F5F8),
    inkSecondary = Color(0xFFA0A4B0),
    inkTertiary = Color(0xFF6D7180),
    accent = Color(0xFF7B84FF),
    accentSoft = Color(0xFF1F223B),
    diffAdd = Color(0xFF34D399),
    diffRemove = Color(0xFFF87171),
    sendButtonActive = Color(0xFFF4F5F8),
    sendButtonIdle = Color(0xFF2D303A),
    sendButtonIconActive = Color(0xFF111114),
    sendButtonIconIdle = Color(0xFF6D7180),
    selectedRowBg = Color(0xFF1D2028),
    divider = Color(0xFF242731),
    warningBg = Color(0xFF2B2112),
    warningInk = Color(0xFFFBBF24),
)

val LocalHubPalette = staticCompositionLocalOf { LightHubPalette }

private val LightColors = lightColorScheme(
    primary = Color(0xFF5A65F6),
    onPrimary = Color.White,
    background = Color.White,
    onBackground = Color(0xFF111114),
    surface = Color.White,
    onSurface = Color(0xFF111114),
    surfaceVariant = Color(0xFFF3F3F6),
    onSurfaceVariant = Color(0xFF6B6B72),
    outline = Color(0xFFE6E6EC),
)

private val DarkColors = darkColorScheme(
    primary = Color(0xFF7B84FF),
    onPrimary = Color(0xFF0E0F12),
    background = Color(0xFF0E0F12),
    onBackground = Color(0xFFF4F5F8),
    surface = Color(0xFF16181D),
    onSurface = Color(0xFFF4F5F8),
    surfaceVariant = Color(0xFF1E2028),
    onSurfaceVariant = Color(0xFFA0A4B0),
    outline = Color(0xFF2B2E38),
)

private val HubTypography = Typography(
    titleLarge = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.SemiBold,
        fontSize = 20.sp,
        lineHeight = 26.sp,
        letterSpacing = (-0.3).sp,
    ),
    titleMedium = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.SemiBold,
        fontSize = 16.sp,
        lineHeight = 22.sp,
        letterSpacing = (-0.2).sp,
    ),
    bodyLarge = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Normal,
        fontSize = 15.sp,
        lineHeight = 22.sp,
    ),
    bodyMedium = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Normal,
        fontSize = 14.sp,
        lineHeight = 20.sp,
    ),
    labelMedium = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Medium,
        fontSize = 12.sp,
        lineHeight = 16.sp,
    ),
    labelSmall = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Normal,
        fontSize = 11.sp,
        lineHeight = 14.sp,
    ),
)

enum class ThemePreference { LIGHT, DARK, SYSTEM }

@Composable
fun OpenDevHubTheme(
    themePreference: ThemePreference = ThemePreference.LIGHT,
    content: @Composable () -> Unit,
) {
    val isDark = when (themePreference) {
        ThemePreference.LIGHT -> false
        ThemePreference.DARK -> true
        ThemePreference.SYSTEM -> isSystemInDarkTheme()
    }
    val palette = if (isDark) DarkHubPalette else LightHubPalette
    val colorScheme = if (isDark) DarkColors else LightColors

    CompositionLocalProvider(LocalHubPalette provides palette) {
        MaterialTheme(
            colorScheme = colorScheme,
            typography = HubTypography,
            content = content,
        )
    }
}
