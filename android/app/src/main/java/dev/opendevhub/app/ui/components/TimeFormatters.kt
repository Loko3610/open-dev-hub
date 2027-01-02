package dev.opendevhub.app.ui.components

import java.time.Duration
import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter

object TimeFormatters {
    private val clockFormat = DateTimeFormatter.ofPattern("h:mm a")

    fun relativeShort(isoTimestamp: String?): String {
        if (isoTimestamp.isNullOrBlank()) return ""
        val instant = runCatching { OffsetDateTime.parse(isoTimestamp).toInstant() }
            .getOrElse { return "" }
        val duration = Duration.between(instant, Instant.now())
        val seconds = duration.seconds.coerceAtLeast(0)
        return when {
            seconds < 60 -> "now"
            seconds < 3600 -> "${seconds / 60}m"
            seconds < 86400 -> "${seconds / 3600}h"
            seconds < 86400 * 7 -> "${seconds / 86400}d"
            else -> "${seconds / (86400 * 7)}w"
        }
    }

    fun shortClock(isoTimestamp: String?): String {
        if (isoTimestamp.isNullOrBlank()) return ""
        return runCatching {
            OffsetDateTime.parse(isoTimestamp)
                .atZoneSameInstant(ZoneId.systemDefault())
                .format(clockFormat)
        }.getOrDefault("")
    }
}
