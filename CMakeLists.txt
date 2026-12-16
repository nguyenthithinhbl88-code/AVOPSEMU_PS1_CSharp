cmake_minimum_required(VERSION 3.23)
project(AVOPSEMU_CSharp NONE)
find_program(DOTNET dotnet REQUIRED)
set(OUT ${CMAKE_BINARY_DIR}/artifacts)
set(BIOS "" CACHE FILEPATH "PS1 BIOS 512 KB")
set(ARGS -c Release --artifacts-path ${OUT})
add_custom_target(avops ALL
  COMMAND ${DOTNET} build ${CMAKE_SOURCE_DIR}/src/AVOPSEMU.App ${ARGS} VERBATIM)
add_custom_target(run
  COMMAND ${DOTNET} run --project ${CMAKE_SOURCE_DIR}/src/AVOPSEMU.App ${ARGS} -- ${BIOS} VERBATIM USES_TERMINAL)
enable_testing()
add_test(NAME cpu COMMAND ${DOTNET} run --project ${CMAKE_SOURCE_DIR}/tests/AVOPSEMU.Tests ${ARGS})
