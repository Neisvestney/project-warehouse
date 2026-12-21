idf_component_register(
    SRCS "main.c" "setup.c" "gateway.c" "printer.c" "indicator.c" "telemetry.c" "pull.c"
    PRIV_REQUIRES esp_driver_uart esp_driver_gpio esp_event esp_netif esp_timer esp-tls esp_wifi
                  http_parser json lwip mbedtls nvs_flash
)
