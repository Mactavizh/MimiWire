cmake_minimum_required(VERSION 3.31.6)
project(mimiwire_android LANGUAGES C)

add_subdirectory(../../../../../core mimiwire-core)
target_compile_options(opus PRIVATE $<$<CONFIG:Debug>:-O2>)

add_library(mimiwire_jni SHARED mimiwire_jni.c)
target_compile_features(mimiwire_jni PRIVATE c_std_11)
target_compile_options(mimiwire_jni PRIVATE -Wall -Wextra)
target_link_libraries(mimiwire_jni PRIVATE mimiwire_core)
target_link_options(mimiwire_jni PRIVATE -Wl,-z,max-page-size=16384)
