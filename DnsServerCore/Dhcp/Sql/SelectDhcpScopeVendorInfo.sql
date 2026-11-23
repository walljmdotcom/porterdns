SELECT
    scope_id
    , position
    , vendor_class_identifier
    , information
FROM dhcp_scope_vendor_info
ORDER BY scope_id, position
