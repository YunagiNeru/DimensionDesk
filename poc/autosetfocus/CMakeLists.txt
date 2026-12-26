cmake_minimum_required(VERSION 3.25)
project(DimensionDeskPocAutoSetFocus LANGUAGES CXX)

add_executable(DimensionDesk.Poc.AutoSetFocus AutoSetFocusProbe.cpp)
target_compile_features(DimensionDesk.Poc.AutoSetFocus PRIVATE cxx_std_17)
target_compile_definitions(DimensionDesk.Poc.AutoSetFocus PRIVATE UNICODE _UNICODE)
target_compile_options(DimensionDesk.Poc.AutoSetFocus PRIVATE /utf-8)
target_link_libraries(DimensionDesk.Poc.AutoSetFocus PRIVATE UIAutomationCore Ole32 OleAut32)
