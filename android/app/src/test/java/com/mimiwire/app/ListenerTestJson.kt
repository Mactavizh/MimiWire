// Android's org.json is a throwing stub in local JVM tests. Supply only the methods
// used by the listener's announcement, hello and stream status messages.
package org.json

import com.google.gson.JsonArray
import com.google.gson.JsonObject
import com.google.gson.JsonParser

class JSONArray(items: Collection<*>) {
    internal val values = JsonArray().apply { items.forEach { add(it.toString()) } }
}

class JSONObject() {
    private var fields = JsonObject()

    constructor(text: String) : this() { fields = JsonParser.parseString(text).asJsonObject }

    fun put(key: String, value: Int) = apply { fields.addProperty(key, value) }
    fun put(key: String, value: Any?) = apply {
        if (value is JSONArray) fields.add(key, value.values) else fields.addProperty(key, value?.toString())
    }
    fun opt(key: String): Any? = fields.get(key)?.asJsonPrimitive?.let {
        if (it.isNumber) it.asInt else it.asString
    }
    fun optJSONArray(key: String): JSONArray? =
        if (fields.get(key)?.isJsonArray == true) JSONArray(emptyList<String>()) else null
    override fun toString() = fields.toString()
}
